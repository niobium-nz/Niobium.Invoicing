"""Exercise the built Invoicing HTTP functions with disposable local settings."""

import argparse
import base64
from contextlib import contextmanager, ExitStack
import hmac
from http.client import HTTPConnection, HTTPException
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import signal
import socket
import subprocess
from tempfile import TemporaryDirectory
import time
from uuid import uuid4

BUILD = Path(__file__).resolve().parents[1] / "src/Niobium.Invoicing.Server/bin/Release/net10.0"
ISSUER = "invoicing-local-smoke"
AUDIENCE = "invoicing-local-http"
CLAIMS_2005 = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/"
CLAIMS_2008 = "http://schemas.microsoft.com/ws/2008/06/identity/claims/"
HTTP_FUNCTIONS = (
    "DeploymentInfo", "GetHTMLInvoice", "NewInvoice", "DebugInvoice",
    "RegisterBiller", "InvoiceMcp", "InvoiceMcpProtectedResource", "InvoiceMcpOAuthAuthorizationServer", "Auth", "RSAS",
    "QueryOwnedBillees", "LookupOwnedBillee", "QueryOwnedInvoices", "LookupOwnedInvoice",
    "InvoiceOperationsPageHtml", "InvoiceEntitlementsPageHtml", "InvoiceEntitlementsPageSession",
    "ReadInvoiceOperatorEntitlement", "ChangeInvoiceOperatorEntitlement", "ReconcileInvoiceOperatorEntitlement",
)
termination_signal = None


def request_termination(signum, _frame):
    # Process creation and cleanup must finish before cancellation unwinds.
    global termination_signal
    termination_signal = signum


def check_for_termination():
    if termination_signal is not None:
        raise SystemExit(128 + termination_signal)


def local_ports(count):
    with ExitStack() as stack:
        sockets = [stack.enter_context(socket.socket()) for _ in range(count)]
        for listener in sockets:
            listener.bind(("127.0.0.1", 0))
        return [listener.getsockname()[1] for listener in sockets]


@contextmanager
def run_process(command, directory, settings, log_name, working_directory=None):
    check_for_termination()
    with (directory / log_name).open("wb") as log:
        process = subprocess.Popen(
            command, cwd=working_directory or directory, env=settings, stdin=subprocess.DEVNULL,
            stdout=log, stderr=subprocess.STDOUT, start_new_session=True,
        )
        try:
            check_for_termination()
            yield process
        finally:
            try:
                os.killpg(process.pid, signal.SIGTERM)
                process.wait(timeout=5)
            except (ProcessLookupError, subprocess.TimeoutExpired):
                pass
            finally:
                # A worker can outlive the process that started it.
                try:
                    os.killpg(process.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                process.wait()


def wait_for_start(process, ready, name):
    deadline = time.monotonic() + 45
    while process.poll() is None and time.monotonic() < deadline:
        check_for_termination()
        try:
            if ready():
                return
        except (OSError, HTTPException):
            pass
        time.sleep(0.25)
    check_for_termination()
    raise RuntimeError(f"{name} did not become ready (exit code {process.poll()}).")


def listening(port):
    with socket.create_connection(("127.0.0.1", port), timeout=1):
        return True


def request(port, method, path, payload=None, bearer=None, application=None):
    check_for_termination()
    headers = {"Accept": "application/json, text/event-stream"}
    if payload is not None:
        headers["Content-Type"] = "application/json"
    if application is not None:
        headers["X-Invoicing-Application"] = str(application)
    if bearer is not None:
        headers["Authorization"] = f"Bearer {bearer}"
    connection = HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        body = None if payload is None else json.dumps(payload)
        connection.request(method, path, body=body, headers=headers)
        response = connection.getresponse()
        return response.status, dict(response.getheaders()), response.read()
    finally:
        connection.close()


def token(key, biller, group, *roles, application_resource=None):
    def encode(value):
        return base64.urlsafe_b64encode(value).decode().rstrip("=")

    header = encode(b'{"alg":"HS256","kid":"0"}')
    claims = {
        "iss": ISSUER, "aud": AUDIENCE, "exp": int(time.time()) + 300,
        CLAIMS_2005 + "sid": str(biller), CLAIMS_2008 + "groupsid": str(group),
    }
    if roles:
        claims[CLAIMS_2008 + "role"] = roles
    if application_resource is not None:
        claims["NB-ApplicationExchangeResource"] = application_resource
    data = f"{header}.{encode(json.dumps(claims).encode())}"
    signature = hmac.digest(key.encode(), data.encode(), "sha256")
    return f"{data}.{encode(signature)}"


def expect_status(name, expected, response):
    status, headers, body = response
    if status != expected:
        raise RuntimeError(f"{name} returned HTTP {status}, expected {expected}.")
    print(f"{name} returned HTTP {status}")
    return {header.lower(): value for header, value in headers.items()}, body


def verify_registration(port, root, private_key, applications):
    # Exercise both app audiences through the real worker. An incomplete registration
    # reaches field validation but never requests a workload token or a Profile write.
    key = root / "local-assertion.pem"
    key.write_bytes(private_key)
    key.chmod(0o600)

    def encoded(value):
        return base64.urlsafe_b64encode(value).rstrip(b"=")

    def assertion(app):
        now = int(time.time())
        header = encoded(b'{"alg":"RS256","kid":"0","typ":"JWT"}')
        claims = encoded(json.dumps({
            "iss": "invoicing-smoke-identity", "aud": str(app), "exp": now + 300, "nbf": now - 30, "iat": now,
            CLAIMS_2005 + "sid": str(uuid4()), CLAIMS_2008 + "groupsid": str(app),
        }).encode())
        payload = header + b"." + claims
        signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", str(key)],
                                   input=payload, capture_output=True, check=True, timeout=15).stdout
        return (payload + b"." + encoded(signature)).decode()

    first, second = applications
    for app in applications:
        _, body = expect_status("App-specific registration validation", 400,
                                request(port, "POST", "/biller/registration", {}, assertion(app), app))
        if "businessname" not in {name.lower() for name in json.loads(body)}:
            raise RuntimeError("The verified user did not reach biller field validation.")
    for selection in (None, second, uuid4()):
        expect_status("Missing, mismatched or unknown registration app", 401,
                      request(port, "POST", "/biller/registration", {}, assertion(first), selection))


def verify_http(port, signing_key, applications):
    biller, group, billee = uuid4(), uuid4(), uuid4()
    invoice = {
        "tenant": str(group), "billerID": str(biller), "billeeID": str(billee),
        "invoiceID": 1, "invoiceItems": [],
    }
    invoice_path = f"/{biller}/invoices/1"
    headers, _ = expect_status("Public link without a token", 404, request(port, "GET", invoice_path))
    if headers.get("cache-control") != "no-store" or headers.get("referrer-policy") != "no-referrer":
        raise RuntimeError("Public link rejection did not set both privacy headers.")
    expect_status("Debug invoice without a Functions key", 401, request(port, "GET", "/debug" + invoice_path))
    headers, _ = expect_status("Application exchange over GET", 405, request(port, "GET", "/token"))
    if headers.get("allow") != "POST" or headers.get("cache-control") != "no-store":
        raise RuntimeError("Token exchange must require POST and prevent caching.")
    expect_status("Application exchange with JSON", 400, request(port, "POST", "/token", {}))
    for label, credential in (("no credential", None), ("application token", token(signing_key, biller, group))):
        headers, _ = expect_status(f"Biller registration with {label}", 401,
                                   request(port, "POST", "/biller/registration", {}, credential))
        if headers.get("cache-control") != "no-store":
            raise RuntimeError("Biller registration must not cache authentication errors.")
    expect_status("Resource grant without credentials", 401, request(port, "GET", "/rsas?type=1&resource=Invoice"))

    issuance_cases = (
        ("Invoice issuance without a bearer", 401, None),
        ("Invoice issuance with a wrong signature", 401, token(secrets.token_hex(32), biller, group)),
        ("Invoice issuance for a different biller", 403, token(signing_key, uuid4(), group)),
        ("Invoice issuance for a different group", 403, token(signing_key, biller, uuid4())),
    )
    for label, status, bearer in issuance_cases:
        expect_status(label, status, request(port, "POST", "/invoices", invoice, bearer))

    for path in ("/.well-known/oauth-protected-resource/mcp", "/.well-known/oauth-authorization-server"):
        headers, _ = expect_status(f"Disabled OAuth discovery at {path}", 404, request(port, "GET", path))
        if headers.get("cache-control") != "no-store":
            raise RuntimeError("Disabled OAuth metadata must return a non-cacheable response from the handler.")

    # Exercise actual Functions routes and shared application bearer parser, not
    # fabricated HttpContext. Invalid typed inputs must stop before storage.
    application_resource = "https://invoicing-smoke.example.invalid"
    application = token(signing_key, biller, applications[0], application_resource=application_resource)
    wrong = token(secrets.token_hex(32), biller, applications[0], application_resource=application_resource)
    wrong_resource = token(signing_key, biller, applications[0], application_resource="https://unrelated.example.invalid")
    unknown_group = token(signing_key, biller, uuid4(), application_resource=application_resource)
    for route, invalid in (
        ("/billees/query", {"limit": 0}),
        ("/billees/get", {"billeeId": "invalid-guid"}),
        ("/invoices/query", {"pageSize": 0}),
        ("/invoices/get", {"invoiceId": 0}),
    ):
        for label, status, bearer in (("anonymous", 401, None), ("invalid application bearer", 401, wrong),
                                      ("wrong configured resource", 403, wrong_resource),
                                      ("unregistered application", 403, unknown_group),
                                      ("verified application, invalid input", 400, application)):
            headers, _ = expect_status(f"Owned query {route} {label}", status,
                                       request(port, "POST", route, invalid, bearer))
            if bearer == application and headers.get("cache-control") != "no-store":
                raise RuntimeError("Owned query invalid-input response must not be cached.")

    # The new operator-administration capability is absent/false by default
    # in this ordinary credential-free host. Even a synthetic administrator
    # application bearer must not reach its shared provisioning service.
    # The existing READ-only operations HTML remains available independently.
    expect_status("Existing operations page in default configuration", 200,
                  request(port, "GET", "/operations"))
    admin = token(signing_key, biller, applications[0], "INVOICING.OPERATIONS.ADMIN",
                  application_resource=application_resource)
    for method, route, payload, bearer in (
        ("GET", "/operations/entitlements", None, None),
        ("POST", "/operations/entitlements/session", {}, None),
        ("POST", "/operations/entitlements/read", {}, admin),
        ("POST", "/operations/entitlements/change", {}, admin),
        ("POST", "/operations/entitlements/reconcile", {}, admin),
    ):
        headers, _ = expect_status(f"Default-disabled operator administration {method} {route}", 404,
                                   request(port, method, route, payload, bearer))
        if headers.get("cache-control") != "no-store":
            raise RuntimeError("Disabled operator administration must refuse without caching.")

    tools_list = {"jsonrpc": "2.0", "id": 1, "method": "tools/list"}
    headers, _ = expect_status("MCP without a bearer", 401, request(port, "POST", "/mcp", tools_list))
    if headers.get("www-authenticate") != "Bearer":
        raise RuntimeError("MCP did not send a Bearer challenge.")
    expect_status("MCP without the read role", 403, request(port, "POST", "/mcp", tools_list,
                                                        token(signing_key, biller, group)))
    read_tools = {"get_invoice_status", "get_invoice_draft", "preview_invoice_draft"}
    draft_tools = {"create_invoice_draft"}
    directory_tools = {"list_billees", "get_billee", "list_invoices", "get_invoice", "preview_invoice_issue"}
    billee_tools = {"create_billee", "update_billee", "disable_billee"}
    issue_tools = {"issue_invoice"}
    read, draft, directory, billees, issue = ("invoicing.mcp." + role
                                             for role in ("read", "draft", "directory", "billees", "issue"))
    cases = (
        ("the read role", (read,), read_tools),
        ("read and draft roles", (read, draft), read_tools | draft_tools),
        ("read and directory roles", (read, directory), read_tools | directory_tools),
        ("read and Billee management roles", (read, billees), read_tools | billee_tools),
        ("read and issue roles", (read, issue), read_tools | issue_tools),
        ("all five current roles", (read, draft, directory, billees, issue),
         read_tools | draft_tools | directory_tools | billee_tools | issue_tools),
        ("a retired management role", (read, "invoicing.mcp.customers"), read_tools),
    )
    for description, roles, expected_tools in cases:
        bearer = token(signing_key, biller, group, *roles)
        label = "MCP discovery with " + description
        headers, body = expect_status(label, 200, request(port, "POST", "/mcp", tools_list, bearer))
        if headers.get("content-type", "").startswith("text/event-stream"):
            body = next(line[6:] for line in body.splitlines() if line.startswith(b"data: {"))
        names = {tool["name"] for tool in json.loads(body)["result"]["tools"]}
        if names != expected_tools:
            raise RuntimeError(f"{label} advertised an unexpected tool set.")


def smoke(root, func, azurite, expected_commit):
    host_port, blob_port, queue_port, table_port = local_ports(4)
    account = "invoicinglocalhost"
    account_key = base64.b64encode(secrets.token_bytes(64)).decode()
    signing_key = secrets.token_hex(32)
    build = root / "host"
    shutil.copytree(BUILD, build, ignore=shutil.ignore_patterns("local.settings.json", "appsettings*.json"))
    environment = {
        name: os.environ[name]
        for name in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64") if name in os.environ
    }
    environment.update({
        "LANG": "C.UTF-8",
        "DOTNET_CLI_HOME": str(root / "dotnet"),
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "FUNCTIONS_CORE_TOOLS_TELEMETRY_OPTOUT": "1",
    })
    check_for_termination()
    key = subprocess.run(["openssl", "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048"],
                         env=environment, capture_output=True, check=True, timeout=15)
    check_for_termination()
    public_key = subprocess.run(["openssl", "pkey", "-pubout"], env=environment, input=key.stdout,
                                capture_output=True, check=True, timeout=15).stdout.decode()
    endpoints = {
        service: f"http://127.0.0.1:{port}/{account}"
        for service, port in (("Blob", blob_port), ("Queue", queue_port), ("Table", table_port))
    }
    connection = ";".join([
        "DefaultEndpointsProtocol=http", f"AccountName={account}", f"AccountKey={account_key}",
        *(f"{service}Endpoint={endpoint}" for service, endpoint in endpoints.items()),
    ])
    applications = (uuid4(), uuid4())
    settings = {
        **environment,
        "FUNCTIONS_WORKER_RUNTIME": "dotnet-isolated",
        "AZURE_FUNCTIONS_ENVIRONMENT": "Development",
        "AzureWebJobsSecretStorageType": "files",
        "FUNCTIONS_SECRETS_PATH": str(root / "secrets"),
        "AzureWebJobsStorage": connection,
        "AzureWebJobsStorage__clientId": str(uuid4()),
        "InvoiceIdentityOptions__Applications__0": str(applications[0]),
        "InvoiceIdentityOptions__Applications__1": str(applications[1]),
        "InvoiceIdentityOptions__ExchangeResource": "https://invoicing-smoke.example.invalid",
        "IdentityServiceOptions__TokenExchangeClientIds__0": "synthetic-smoke-client",
        "IdentityServiceOptions__IDTokenIssuer": "invoicing-smoke-identity",
        "StorageTableOptions__FullyQualifiedDomainName": endpoints["Table"],
        "IdentityServiceOptions__AccessTokenAudience": AUDIENCE,
        "IdentityServiceOptions__AccessTokenIssuer": ISSUER,
        "IdentityServiceOptions__AccessTokenSecret": signing_key,
        "IdentityServiceOptions__IDTokenPublicKey": public_key,
        "ProfileOptions__ProfileServiceHost": f"http://127.0.0.1:{host_port}",
        "ProfileOptions__ProfileAppID": str(uuid4()),
    }
    emulator = [
        azurite, "--location", str(root / "azurite"), "--disableTelemetry",
        "--blobHost", "127.0.0.1", "--blobPort", str(blob_port),
        "--queueHost", "127.0.0.1", "--queuePort", str(queue_port),
        "--tableHost", "127.0.0.1", "--tablePort", str(table_port),
    ]
    host = [
        func, "start", "--no-build", "--enableAuth", "--address", "127.0.0.1",
        "--port", str(host_port), "--functions", *HTTP_FUNCTIONS,
    ]
    with run_process(emulator, root, {**environment, "AZURITE_ACCOUNTS": f"{account}:{account_key}"},
                     "azurite.log") as storage:
        wait_for_start(storage, lambda: all(listening(port) for port in (blob_port, queue_port, table_port)), "Azurite")
        with run_process(host, build, settings, "functions.log") as functions:
            wait_for_start(functions, lambda: request(host_port, "GET", "/health")[0] == 200, "Functions host")
            _, body = expect_status("Local Functions health", 200, request(host_port, "GET", "/health"))
            health = json.loads(body)
            if health.get("status") != "ready" or health.get("commit") != expected_commit:
                raise RuntimeError(
                    "Unexpected health response. Build with -p:SourceRevisionId set to the expected commit."
                )
            verify_http(host_port, signing_key, applications)
            verify_registration(host_port, root, key.stdout, applications)


def verify_operator_storage_fixture(root, azurite):
    """Run the actual shared role/receipt integration against a disposable default Azurite account."""
    root.mkdir()
    blob_port, queue_port, table_port = local_ports(3)
    environment = {name: os.environ[name] for name in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "NUGET_PACKAGES")
                   if name in os.environ}
    environment.update({
        "LANG": "C.UTF-8",
        "DOTNET_CLI_HOME": str(root / "dotnet"),
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        # This is the fixture's explicit local emulator boundary, never a host setting.
        "NIOBIUM_INVOICING_TEST_TABLE_ENDPOINT": f"http://127.0.0.1:{table_port}/devstoreaccount1",
    })
    public_config = root / "NuGet.Config"
    public_config.write_text(
        '<?xml version="1.0" encoding="utf-8"?>'
        '<configuration><packageSources><clear />'
        '<add key="nuget.org" value="https://api.nuget.org/v3/index.json" />'
        '</packageSources><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>',
        encoding="utf-8")
    project = Path(__file__).resolve().parents[1] / "src/Niobium.Invoicing.Integration.Tests/Niobium.Invoicing.Integration.Tests.csproj"
    test_name = ("Niobium.Invoicing.Integration.Tests.StorageFlowTests."
                 "Operator_authority_uses_actual_shared_storage_policy_and_fresh_exchange_receipt")
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise RuntimeError("Pinned .NET diagnostic tool is unavailable.")

    def checked(command, log_name):
        # The repository's global.json selects Microsoft.Testing.Platform.
        # Use that actual source root as cwd, keeping the fixture/emulator and logs private.
        with run_process(command, root, environment, log_name, working_directory=project.parents[2]) as process:
            deadline = time.monotonic() + 240
            while process.poll() is None and time.monotonic() < deadline:
                check_for_termination()
                time.sleep(0.25)
            check_for_termination()
            if process.poll() != 0:
                # Print bounded source/test status only (never fixture credentials or raw messages).
                output = re.sub(r"\x1b\[[0-9;]*m", "", (root / log_name).read_text(encoding="utf-8", errors="replace"))
                for line in output.splitlines():
                    match = re.search(r"\b(?:error (?:CS|NU|MSB)\d+|MSBUILD : error|Unknown switch|Assertion failed|Test run summary: (?:Failed!|Passed!)|(?:total|failed|succeeded|skipped):\s*\d+)\b", line)
                    if match:
                        print("Local fixture diagnostic:", match.group())
                    if re.search(r"\bat Niobium\.Invoicing\.Integration\.Tests\.", line):
                        print("Local fixture stack:", line.split(" in ")[0].strip()[:180])
                raise RuntimeError(f"Local operator storage fixture {log_name} failed or timed out.")
        return (root / log_name).read_text(encoding="utf-8", errors="replace")

    # No AZURITE_ACCOUNTS override, cloud credential, or real service endpoint:
    # the published development account matches StorageFlowTests' own guard.
    emulator = [azurite, "--location", str(root / "azurite"), "--disableTelemetry",
                "--blobHost", "127.0.0.1", "--blobPort", str(blob_port),
                "--queueHost", "127.0.0.1", "--queuePort", str(queue_port),
                "--tableHost", "127.0.0.1", "--tablePort", str(table_port)]
    with run_process(emulator, root, environment, "role-azurite.log") as storage:
        wait_for_start(storage, lambda: all(listening(port) for port in (blob_port, queue_port, table_port)),
                       "Role fixture Azurite")
        checked([dotnet, "restore", str(project), "--configfile", str(public_config)], "role-restore.log")
        result = checked([dotnet, "test", "--project", str(project), "--configuration", "Release",
                          "--no-restore", "--filter", "FullyQualifiedName=" + test_name], "role-test.log")
        # Require actual execution of exactly one fixture, not a filtered-out or inconclusive proof.
        result = re.sub(r"\x1b\[[0-9;]*m", "", result)
        counts = {name: re.findall(rf"(?m)^\s*{name}:\s*(\d+)\s*$", result)
                  for name in ("total", "failed", "succeeded", "skipped")}
        if counts != {"total":["1"], "failed":["0"], "succeeded":["1"], "skipped":["0"]}:
            raise RuntimeError("The actual local operator storage fixture did not execute one successful case.")
        print("Actual local shared operator storage/role/receipt integration: 1/1, no failures or skips.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("commit", help="full commit SHA of the Release build")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-f]{40}", args.commit) or not (BUILD / "functions.metadata").is_file():
        parser.error("Build the Release solution and supply its full commit SHA.")
    func, azurite = shutil.which("func"), shutil.which("azurite")
    if not func or not azurite or not shutil.which("openssl"):
        parser.error("Put Azure Functions Core Tools, Azurite and OpenSSL on PATH.")
    with TemporaryDirectory(prefix="invoicing-local-smoke-") as temporary:
        smoke(Path(temporary), func, azurite, args.commit)
        verify_operator_storage_fixture(Path(temporary) / "operator-storage", azurite)
    check_for_termination()


if __name__ == "__main__":
    signal.signal(signal.SIGINT, request_termination)
    signal.signal(signal.SIGTERM, request_termination)
    main()
