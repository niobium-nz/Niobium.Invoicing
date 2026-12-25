"""Private-workflow boundary for one exact read-only invoice incident.

No raw identifiers are printed. Never run from the public source repository.
The separate private workflow chooses the actual deployed source and verifies its
reviewed-main ancestry before building the command, without Azure credentials.
"""
import argparse
import json
import os
import re
import subprocess
import sys
import urllib.request
from pathlib import Path
from uuid import UUID

PRIVATE_REPOSITORY = "niobium-nz/Niobium.Invoicing.Operations"
HOSTS = {"test": "https://test.api.invoicing.niobium.co.nz", "prod": "https://api.invoicing.niobium.co.nz"}
STATUSES = {"classified", "inconclusive", "interrupted", "azure_login_unavailable", "storage_permission_denied",
            "storage_unavailable", "access_denied", "read_or_release_unavailable", "policy_or_release_unverified"}
REPORT_ENUMS = {
    "observation": {"Stable", "NotFoundOrOutOfScope", "ConcurrentChange", "InvalidCheckpoint",
                    "ReservedWithoutParent", "CompletedParentMissing"},
    "preparation": {None, "Draft", "Preparing", "Retryable", "Ready", "Frozen"},
    "operation": {"None", "Reserved", "Completed"},
    "lines": {"Unchecked", "SharedLegacyPartition", "Verified", "PartialOrMismatched", "TooManyLines"},
    "delivery": {"Unchecked", "NotRequested", "Unknown", "QueueAcceptedWithoutReceipt", "RequestedWithoutReceipt",
                 "ReceiptWithoutSubmissionOrDelivery", "SubmittedNotDelivered", "ConfirmedDelivered",
                 "DefiniteSubmissionFailure", "ProviderDeliveryProblem", "Unsupported"},
    "nextAction": {"None", "RecheckReadOnly", "InvestigateIntegrity", "OriginalExactRequestRequired",
                   "HoldUntilWriterFenced", "NotificationOwnerReview"},
}


def require(valid):
    if not valid:
        raise ValueError("Private incident request or evidence is invalid.")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result)
        result[key] = value
    return result


def read_json(data, maximum):
    require(len(data) <= maximum)
    return json.loads(data, object_pairs_hook=unique_object)


def current_dispatch(env):
    require(env.get("GITHUB_REPOSITORY") == PRIVATE_REPOSITORY
            and env.get("GITHUB_EVENT_NAME") == "workflow_dispatch" and env.get("GITHUB_REF") == "refs/heads/main")
    with Path(env["GITHUB_EVENT_PATH"]).open("rb") as source:
        event = read_json(source.read(256 * 1024 + 1), 256 * 1024)
    require(event["repository"]["full_name"] == PRIVATE_REPOSITORY and event["repository"]["private"] is True)
    inputs = event["inputs"]
    require(type(inputs) is dict and set(inputs) <= {"environment", "reference", "management_group"}
            and inputs.get("environment") in HOSTS)
    return inputs


def guid(raw):
    require(isinstance(raw, str) and re.fullmatch(r"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}", raw))
    value = UUID(raw)
    require(value.int != 0)
    return str(value)


def target(inputs, env, commit):
    require(re.fullmatch(r"[a-f0-9]{40}", commit))
    stage = inputs["environment"]
    require(stage in HOSTS)
    reference = inputs.get("reference")
    require(isinstance(reference, str) and len(reference) <= 80 and reference.count("@") == 1)
    local, biller = reference.split("@")
    group = inputs.get("management_group") or env.get("INCIDENT_DEFAULT_MANAGEMENT_GROUP")
    result = {"stage": stage, "expectedCommit": commit, "tenantId": guid(env.get("AZURE_TENANT_ID")),
              "biller": guid(biller), "managementGroup": guid(group)}
    if re.fullmatch(r"[1-9][0-9]{0,18}", local):
        invoice_id = int(local)
        require(invoice_id <= 9223372036854775807)
        result["invoiceId"] = invoice_id
    else:
        result["operationId"] = guid(local)
    return result


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def current_release(stage, opener=None):
    require(stage in HOSTS)
    opener = opener or urllib.request.build_opener(NoRedirect())
    url = HOSTS[stage] + "/health"
    request = urllib.request.Request(url, headers={"Accept": "application/json", "Cache-Control": "no-cache"})
    with opener.open(request, timeout=15) as response:
        require(response.status == 200 and response.geturl() == url)
        body = read_json(response.read(4097), 4096)
    require(body["status"] == "ready" and body["billeeWireVersion"] == 2 and body["privatePersistenceVersion"] == 1
            and re.fullmatch(r"[a-f0-9]{40}", body["commit"]))
    return body["commit"]


def safe_report(raw):
    value = read_json(raw, 4096)
    require(type(value) is dict and value.get("status") in STATUSES and set(value) <= {"status", "report"})
    if value["status"] in {"classified", "inconclusive"}:
        report = value["report"]
        require(type(report) is dict and set(report) == set(REPORT_ENUMS))
        require(all(report[key] in allowed for key, allowed in REPORT_ENUMS.items()))
        require((value["status"] == "inconclusive") == (report["observation"] == "ConcurrentChange"))
    else:
        require("report" not in value)
    return value


def invoke(inputs, env, commit, executable, runner=subprocess.run):
    policy = target(inputs, env, commit)
    result = runner(["dotnet", str(executable), "diagnose-invoice"], input=json.dumps(policy).encode("utf8"),
                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=150, check=False)
    report = safe_report(result.stdout)
    require((result.returncode == 0) == (report["status"] == "classified"))
    return report


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("release", "invoke"))
    parser.add_argument("--commit")
    parser.add_argument("--executable", type=Path)
    args = parser.parse_args()
    try:
        inputs = current_dispatch(os.environ)
        if args.mode == "release":
            commit = current_release(inputs["environment"])
            with open(os.environ["GITHUB_OUTPUT"], "a") as out:
                print("stage=" + inputs["environment"], file=out)
                print("commit=" + commit, file=out)
            return 0
        require(args.commit is not None and args.executable is not None and args.executable.is_file())
        report = invoke(inputs, os.environ, args.commit, args.executable)
        # Values have been checked against fixed enum lists; no provider response,
        # business record, exception body or identifier is returned to the operator log.
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as out:
            print("## Read-only invoice incident\n", file=out)
            print("Status: " + report["status"], file=out)
            for key, value in report.get("report", {}).items():
                print(f"- {key}: {value}", file=out)
        return 0 if report["status"] == "classified" else 1
    except Exception:
        print("Private incident request, release or evidence could not be verified.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

