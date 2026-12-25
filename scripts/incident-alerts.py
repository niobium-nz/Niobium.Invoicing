"""Manage only the two reviewed same-tier incident alert definitions.

No data-plane operations, notifications, or recovery actions. Plan never writes.
"""
import json
import os
from pathlib import Path
import subprocess
from uuid import UUID

MANAGED_BY = "niobium-invoicing-incident-alerts-v1"
CRITERIA_TYPE = "Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria"
NAMESPACE_TYPE = "Microsoft.ServiceBus/namespaces"
QUEUE = "issueinvoicecommand"
PHASES = {"plan", "enable", "disable"}
POLICY = {
    "deadletter": ("PT5M", [("deadletter", "DeadletteredMessages", "GreaterThan", "Maximum")]),
    "stalled": ("PT15M", [("backlog", "ActiveMessages", "GreaterThan", "Minimum"),
                         ("completion", "CompleteMessage", "LessThanOrEqual", "Total")]),
}


class Unverified(Exception):
    pass


def require(check, reason):
    if not check:
        raise Unverified(reason)


def azure(*args):
    try:
        call = subprocess.run(["az", *args, "--only-show-errors", "--output", "json"],
                              capture_output=True, timeout=120)
        if call.returncode:
            denied = any(code in call.stderr for code in (b"AuthorizationFailed", b"Forbidden"))
            raise Unverified("Azure alert permission denied" if denied else "Azure alert operation unavailable")
        return json.loads(call.stdout)
    except (OSError, subprocess.TimeoutExpired, ValueError):
        raise Unverified("Azure alert response unavailable") from None


def select(env):
    stage, action = env["ALERT_ENVIRONMENT"], env["ALERT_ACTION"]
    require(stage in {"test", "prod"} and action in PHASES, "invalid tier or action")
    tenant, subscription = UUID(env["ALERT_TENANT_ID"]), UUID(env["ALERT_SUBSCRIPTION_ID"])
    account = azure("account", "show", "--query", "{id:id,tenant:tenantId}")
    require(tenant.int and subscription.int and UUID(account["id"]) == subscription
            and UUID(account["tenant"]) == tenant, "wrong Azure account")
    group = f"rg-niobium-invoicing-{stage}"
    namespace = f"niobiuminvoicing-sb-{stage}"
    group_id = f"/subscriptions/{subscription}/resourceGroups/{group}"
    broker = f"{group_id}/providers/{NAMESPACE_TYPE}/{namespace}"
    actual = azure("servicebus", "queue", "show", "--resource-group", group, "--namespace-name",
                   namespace, "--name", QUEUE, "--query", "id")
    require(actual.lower() == f"{broker}/queues/{QUEUE}".lower(), "wrong invoice queue")
    rules = {suffix: f"{group_id}/providers/Microsoft.Insights/metricAlerts/niobiuminvoicing-invoice-command-{stage}-{suffix}"
             for suffix in POLICY}
    return stage, action, group, broker, rules


def validate(rule, suffix, stage, broker, resource_id, enabled=None):
    require(rule["id"].lower() == resource_id.lower()
            and rule.get("location", "").lower() == "global"
            and rule["tags"].get("managedBy") == MANAGED_BY
            and rule["tags"].get("environment") == stage, "existing alert is not owned by the reviewed policy")
    p = rule["properties"]
    require(type(p["enabled"]) is bool and (enabled is None or p["enabled"] == enabled)
            and p.get("autoMitigate") is True and p["evaluationFrequency"] == "PT1M"
            and p["windowSize"] == POLICY[suffix][0] and p["severity"] == 2
            and [item.lower() for item in p["scopes"]] == [broker.lower()]
            and p.get("actions", []) == [], "alert configuration changed outside reviewed policy")
    criteria = p["criteria"]
    require(criteria["odata.type"] == CRITERIA_TYPE and len(criteria["allOf"]) == len(POLICY[suffix][1]),
            "alert criteria do not match")
    got = set()
    for item in criteria["allOf"]:
        require(item["criterionType"] == "StaticThresholdCriterion"
                and item["metricNamespace"].lower() == NAMESPACE_TYPE.lower()
                and item["threshold"] == 0 and item.get("skipMetricValidation", False) is False,
                "alert metric changed")
        dims = item["dimensions"]
        require(len(dims) == 1 and dims[0]["name"].lower() == "entityname"
                and dims[0]["operator"] == "Include" and dims[0]["values"] == [QUEUE], "alert queue scope changed")
        got.add((item["name"], item["metricName"], item["operator"], item["timeAggregation"]))
    require(got == set(POLICY[suffix][1]), "alert criteria differ from reviewed thresholds")
    return p["enabled"]


def existing(group, stage, broker, rules):
    present = azure("resource", "list", "--resource-group", group, "--resource-type",
                    "Microsoft.Insights/metricAlerts", "--query", "[].id")
    require(isinstance(present, list) and all(isinstance(x, str) for x in present), "invalid alert inventory")
    known = {item.lower() for item in present}
    result = {}
    for suffix, resource_id in rules.items():
        if resource_id.lower() not in known:
            result[suffix] = None
            continue
        current = azure("resource", "show", "--ids", resource_id, "--api-version", "2018-03-01")
        result[suffix] = validate(current, suffix, stage, broker, resource_id)
    return result


def planned_changes(raw, rules):
    require(isinstance(raw, list), "unexpected what-if response")
    exact = {item.lower(): suffix for suffix, item in rules.items()}
    result = {}
    for change in raw:
        kind = change["changeType"]
        if kind == "Ignore":
            continue
        resource = change["resourceId"].lower()
        require(resource in exact and kind in {"Create", "Modify", "NoChange"}
                and exact[resource] not in result, "unexpected infrastructure change")
        result[exact[resource]] = kind
    require(set(result) == set(rules), "what-if omitted a managed rule")
    return result


def main(env):
    try:
        stage, action, group, broker, rules = select(env)
        before = existing(group, stage, broker, rules)
        enable = action != "disable"  # plan previews the explicit enable operation.
        desired = {suffix: enable if enable or current is not None else None for suffix, current in before.items()}
        selected = {suffix: resource for suffix, resource in rules.items() if desired[suffix] is not None}
        template = Path(__file__).resolve().parents[1] / "infra" / "incident-alerts.bicep"
        params = ["--resource-group", group, "--template-file", str(template),
                  "--parameters", f"environmentName={stage}", f"enabled={str(enable).lower()}",
                  f"deployDeadletter={str('deadletter' in selected).lower()}",
                  f"deployStalled={str('stalled' in selected).lower()}"]
        # ARM only distinguishes Modify/NoChange under FullResourcePayloads;
        # project to IDs and change kinds before Python receives the result.
        delta = planned_changes(azure("deployment", "group", "what-if", *params, "--no-pretty-print",
                                      "--result-format", "FullResourcePayloads", "--query",
                                      "changes[].{changeType:changeType,resourceId:resourceId}"), selected) if selected else {}
        receipt = {"environment": stage, "action": action, "previousEnabled": before,
                   "planned": delta, "enabledIfApplied": enable, "actionGroups": 0,
                   "metricTimeSeries": 3}
        if action == "plan":
            print(json.dumps(receipt, separators=(",", ":")))
            return 0
        # An external edit between planning and apply would be overwritten.
        # Re-read the exact known rules immediately and refuse changed settings.
        require(existing(group, stage, broker, rules) == before, "alert settings changed since plan")
        if before == desired and all(change == "NoChange" for change in delta.values()):
            receipt["verifiedEnabled"] = before
            print(json.dumps(receipt, separators=(",", ":")))
            return 0
        create = azure("deployment", "group", "create", *params, "--mode", "Incremental",
                       "--name", "invoicing-incident-alerts-v1", "--query", "properties.provisioningState")
        require(create == "Succeeded", "alert ARM deployment did not prove success")
        after = existing(group, stage, broker, rules)
        require(after == desired, "alert readback differs from requested action")
        receipt["verifiedEnabled"] = after
        print(json.dumps(receipt, separators=(",", ":")))
        return 0
    except (Unverified, KeyError, TypeError, ValueError) as error:
        print(json.dumps({"status": "unverified_alert_action",
                          "reason": str(error) if isinstance(error, Unverified) else "invalid Azure response"},
                         separators=(",", ":")))
        return 1


if __name__ == "__main__":
    raise SystemExit(main(os.environ))
