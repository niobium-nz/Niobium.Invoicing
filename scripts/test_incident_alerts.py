import copy
import importlib.util
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
import unittest
from uuid import UUID

spec = importlib.util.spec_from_file_location("incident_alerts", Path(__file__).with_name("incident-alerts.py"))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

STAGE = "test"
SUB = "00000000-0000-4000-8000-000000000001"
TENANT = "00000000-0000-4000-8000-000000000002"
GROUP = f"rg-niobium-invoicing-{STAGE}"
BASE = f"/subscriptions/{SUB}/resourceGroups/{GROUP}/providers/"
BROKER = BASE + "Microsoft.ServiceBus/namespaces/niobiuminvoicing-sb-test"
RULES = {s: BASE + "Microsoft.Insights/metricAlerts/niobiuminvoicing-invoice-command-test-" + s for s in module.POLICY}
ENV = {"ALERT_ENVIRONMENT": STAGE, "ALERT_ACTION": "plan", "ALERT_SUBSCRIPTION_ID": SUB, "ALERT_TENANT_ID": TENANT}


def rule(suffix, enabled=False):
    return {
        "id": RULES[suffix], "location": "global",
        "tags": {"managedBy": module.MANAGED_BY, "environment": STAGE},
        "properties": {
            "enabled": enabled, "scopes": [BROKER], "severity": 2, "autoMitigate": True,
            "evaluationFrequency": "PT1M", "windowSize": module.POLICY[suffix][0], "actions": [],
            "criteria": {"odata.type": module.CRITERIA_TYPE, "allOf": [
                {"name": name, "metricName": metric, "operator": comparison, "timeAggregation": aggregation,
                 "criterionType": "StaticThresholdCriterion", "threshold": 0, "skipMetricValidation": False,
                 "metricNamespace": module.NAMESPACE_TYPE,
                 "dimensions": [{"name": "EntityName", "operator": "Include", "values": ["issueinvoicecommand"]}]}
                for name, metric, comparison, aggregation in module.POLICY[suffix][1]
            ]},
        },
    }


class ContractTests(unittest.TestCase):
    def test_owned_exact_rule_accepts_both_enabled_states(self):
        for suffix in RULES:
            self.assertFalse(module.validate(rule(suffix), suffix, STAGE, BROKER, RULES[suffix]))
            self.assertTrue(module.validate(rule(suffix, True), suffix, STAGE, BROKER, RULES[suffix], True))

    def test_unknown_owner_action_group_or_dimension_refused(self):
        suffix = "deadletter"
        for edit in (
            lambda obj: obj["tags"].update(managedBy="external"),
            lambda obj: obj["properties"]["actions"].append({"actionGroupId": "/another-group"}),
            lambda obj: obj["properties"]["criteria"]["allOf"][0]["dimensions"][0]["values"].append("other-queue"),
            lambda obj: obj["properties"].update(scopes=[BROKER.replace("-test", "-prod")]),
        ):
            value = rule(suffix)
            edit(value)
            with self.assertRaises(module.Unverified):
                module.validate(value, suffix, STAGE, BROKER, RULES[suffix])

    def test_missing_criterion_metric_validation_and_threshold_refused(self):
        suffix = "stalled"
        for edit in (
            lambda obj: obj["properties"]["criteria"]["allOf"].pop(),
            lambda obj: obj["properties"]["criteria"]["allOf"][0].update(skipMetricValidation=True),
            lambda obj: obj["properties"]["criteria"]["allOf"][0].update(threshold=2),
        ):
            value = rule(suffix)
            edit(value)
            with self.assertRaises(module.Unverified):
                module.validate(value, suffix, STAGE, BROKER, RULES[suffix])

    def test_only_two_incremental_changes_allowed(self):
        result = [{"changeType": "Create", "resourceId": RULES["deadletter"]},
                  {"changeType": "Modify", "resourceId": RULES["stalled"]},
                  {"changeType": "Ignore", "resourceId": BROKER}]
        self.assertEqual({"deadletter": "Create", "stalled": "Modify"}, module.planned_changes(result, RULES))
        for changed in (result[:1], result + [{"changeType": "Delete", "resourceId": BROKER}],
                        result + [result[0]], [dict(result[0], changeType="Deploy"), result[1]]):
            with self.assertRaises(module.Unverified):
                module.planned_changes(changed, RULES)

    def test_plan_no_create_and_wrong_tier_guard(self):
        values = [{"id": SUB, "tenant": TENANT}, BROKER + "/queues/issueinvoicecommand",
                  [], [{"resourceId": item, "changeType": "Create"} for item in RULES.values()]]
        with patch.object(module, "azure", side_effect=values) as azure, patch("builtins.print") as report:
            self.assertEqual(0, module.main(ENV))
            self.assertEqual(4, azure.call_count)
            self.assertNotIn(("deployment", "group", "create"), [call.args[:3] for call in azure.call_args_list])
            receipt = json.loads(report.call_args.args[0])
            self.assertNotIn("verifiedEnabled", receipt)
            self.assertEqual(3, receipt["metricTimeSeries"])
        with patch.object(module, "azure", return_value={"id": TENANT, "tenant": TENANT}) as azure, patch("builtins.print"):
            self.assertEqual(1, module.main(ENV))
            self.assertEqual(1, azure.call_count)

    def test_enable_rechecks_exact_rules_and_verifies_deployed_state(self):
        changes = [{"resourceId": item, "changeType": "Create"} for item in RULES.values()]
        values = [{"id": SUB, "tenant": TENANT}, BROKER + "/queues/issueinvoicecommand",
                  [], changes, [], "Succeeded", list(RULES.values()), rule("deadletter", True), rule("stalled", True)]
        with patch.object(module, "azure", side_effect=values) as azure, patch("builtins.print") as report:
            self.assertEqual(0, module.main(dict(ENV, ALERT_ACTION="enable")))
            self.assertEqual(9, azure.call_count)
            self.assertEqual(1, sum(call.args[:3] == ("deployment", "group", "create") for call in azure.call_args_list))
            receipt = json.loads(report.call_args.args[0])
            self.assertTrue(all(receipt["verifiedEnabled"].values()))

    def test_provider_metric_names_and_full_what_if_contract(self):
        self.assertIn(("completion", "CompleteMessage", "LessThanOrEqual", "Total"), module.POLICY["stalled"][1])
        template = (Path(__file__).resolve().parents[1] / "infra" / "incident-alerts.bicep").read_text()
        self.assertIn("metricName: 'CompleteMessage'", template)
        self.assertNotIn("metricName: 'CompletedMessages'", template)
        changes = [{"resourceId": item, "changeType": "NoChange"} for item in RULES.values()]
        owned = [RULES["deadletter"], RULES["stalled"]]
        values = [{"id": SUB, "tenant": TENANT}, BROKER + "/queues/issueinvoicecommand",
                  owned, rule("deadletter", True), rule("stalled", True), changes,
                  owned, rule("deadletter", True), rule("stalled", True)]
        with patch.object(module, "azure", side_effect=values) as azure, patch("builtins.print"):
            self.assertEqual(0, module.main(dict(ENV, ALERT_ACTION="enable")))
            what_if = next(call.args for call in azure.call_args_list if call.args[:3] == ("deployment", "group", "what-if"))
            self.assertEqual("FullResourcePayloads", what_if[what_if.index("--result-format")+1])
            self.assertEqual("changes[].{changeType:changeType,resourceId:resourceId}", what_if[what_if.index("--query")+1])
            self.assertFalse(any(call.args[:3] == ("deployment", "group", "create") for call in azure.call_args_list))

    def test_disable_absent_is_noop_and_partial_does_not_create_missing_alert(self):
        with patch.object(module, "azure", side_effect=[{"id": SUB, "tenant": TENANT},
                BROKER + "/queues/issueinvoicecommand", [], []]) as azure, patch("builtins.print"):
            self.assertEqual(0, module.main(dict(ENV, ALERT_ACTION="disable")))
            self.assertFalse(any(call.args[:2] == ("deployment", "group") for call in azure.call_args_list))
        owned = [RULES["deadletter"]]
        changes = [{"resourceId": RULES["deadletter"], "changeType": "Modify"}]
        values = [{"id": SUB, "tenant": TENANT}, BROKER + "/queues/issueinvoicecommand",
                  owned, rule("deadletter", True), changes, owned, rule("deadletter", True),
                  "Succeeded", owned, rule("deadletter", False)]
        with patch.object(module, "azure", side_effect=values) as azure, patch("builtins.print") as report:
            self.assertEqual(0, module.main(dict(ENV, ALERT_ACTION="disable")))
            create = next(call.args for call in azure.call_args_list if call.args[:3] == ("deployment", "group", "create"))
            self.assertIn("deployDeadletter=true", create)
            self.assertIn("deployStalled=false", create)
            self.assertEqual({"deadletter": False, "stalled": None}, json.loads(report.call_args.args[0])["verifiedEnabled"])

    def test_changed_plan_refuses_write(self):
        changes = [{"resourceId": item, "changeType": "Create"} for item in RULES.values()]
        values = [{"id": SUB, "tenant": TENANT}, BROKER + "/queues/issueinvoicecommand",
                  [], changes, [RULES["deadletter"]], rule("deadletter", True)]
        with patch.object(module, "azure", side_effect=values) as azure, patch("builtins.print"):
            self.assertEqual(1, module.main(dict(ENV, ALERT_ACTION="enable")))
            self.assertFalse(any(call.args[:3] == ("deployment", "group", "create") for call in azure.call_args_list))

    def test_diagnostic_and_alert_jobs_use_existing_environment_without_native_deployment(self):
        root=Path(__file__).resolve().parents[1]/".github/workflows"
        for name,selector in (("invoice-incident-alerts.yml","${{ inputs.environment }}"),
                              ("invoice-incident-diagnostics.yml","${{ needs.select.outputs.tier }}")):
            source=(root/name).read_text()
            self.assertIn(f"environment:\n      name: {selector}\n      deployment: false",source)
            self.assertNotIn("revoke_incompatible_sessions",source)

if __name__ == "__main__":
    unittest.main()
