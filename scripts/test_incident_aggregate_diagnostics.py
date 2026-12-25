"""Synthetic aggregates only: no Azure, invoice reads or notifications."""
from datetime import datetime,timedelta,timezone
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch
from contextlib import redirect_stdout
from io import StringIO
import json
from uuid import uuid4

spec=importlib.util.spec_from_file_location("incident_diagnostic",Path(__file__).with_name("incident-aggregate-diagnostics.py"))
diag=importlib.util.module_from_spec(spec)
spec.loader.exec_module(diag)

NOW=datetime(2026,12,25,10,13,46,tzinfo=timezone.utc)
START,END=diag.window(NOW,30)
SUB=str(uuid4())
TENANT=str(uuid4())
HEALTH=(2,"a"*40)
QUEUE=dict(active=0,dead=0,scheduled=0,status="Active")


class IncidentDiagnosticsTests(unittest.TestCase):
    def test_bounded_complete_window_and_only_fixed_aggregate_query(self):
        self.assertEqual(END,NOW.replace(minute=0,second=0,microsecond=0))
        self.assertEqual(END-START,timedelta(minutes=30))
        with self.assertRaises(diag.Unverified):
            diag.window(NOW,600)
        for stage in ("test","prod"):
            query=diag.metric_query(stage,START,END)
            self.assertIn(f'cloud_RoleName == "Niobium.Invoicing.Server.{stage.title()}"',query)
            self.assertIn("valueMax",query)
            self.assertIn("samples==1",query)
            self.assertNotIn("operation_Id",query)
            self.assertNotIn("recipient",query)
            self.assertNotIn("message",query)

    def test_exact_bins_distinguish_missing_and_bad_max(self):
        rows=[[diag.iso(START),3,61.0,4,1,0],[diag.iso(START+diag.BIN),0,None,5,0,1]]
        parsed=diag.parse_bins(rows,START,END)
        self.assertEqual(parsed[START]["ageMax"],61)
        self.assertIsNone(parsed[START+diag.BIN]["ageMax"])
        for malformed in (rows+[rows[0]],[[diag.iso(START),0,61,4,0,0]],
                          [[diag.iso(START),3,None,4,0,0]],[[diag.iso(START),1,60,2,2,1]],
                          [[diag.iso(START+timedelta(seconds=1)),1,60,4,0,0]]):
            with self.assertRaises(diag.Unverified):
                diag.parse_bins(malformed,START,END)

    def test_actionable_symptoms_are_separate_from_coverage_and_not_delivery_proof(self):
        def bin(age,failed):
            return dict(ageSamples=1,ageMax=age,processed=10,failed=failed,cancelled=0)
        complete={START+diag.BIN*i:bin(61,3) for i in range(6)}
        points={NOW.replace(second=0,microsecond=0)+timedelta(minutes=i):1 for i in range(15)}
        completed={key:0 for key in points}
        signals=diag.classify(QUEUE|dict(dead=1),complete,START,END,True,(points,completed))
        for expected in ("dead_letter_backlog","sustained_observed_processing_age",
                         "sustained_failed_processing_attempts","sustained_broker_backlog_without_completion"):
            self.assertIn(expected,signals)
        del complete[START+diag.BIN*2]
        for index in (3,4,5):
            complete[START+diag.BIN*index]=bin(1,0)
        signals=diag.classify(QUEUE,complete,START,END,True,({},completed))
        self.assertNotIn("sustained_observed_processing_age",signals)
        self.assertNotIn("sustained_failed_processing_attempts",signals)
        self.assertNotIn("sustained_broker_backlog_without_completion",signals)
        self.assertIn("incomplete_broker_metric_coverage",signals)
        self.assertIn("incomplete_metric_bin_coverage",signals)
        self.assertIn("active_backlog_without_observed_processing",diag.classify(QUEUE|dict(active=1),{},START,END,True))
        self.assertNotIn("dead_letter_backlog",diag.classify(QUEUE,{},START,END,True))

    def test_platform_metric_dimension_and_complete_points_are_exact(self):
        start,end=diag.broker_window(NOW)
        rows=[{"name":{"value":"ActiveMessages"},"timeseries":[{"metadatavalues":[{"name":{"value":"EntityName"},"value":"issueinvoicecommand"}],
                  "data":[{"timeStamp":diag.iso(start+timedelta(minutes=i)),"minimum":1} for i in range(15)]}]}]
        self.assertEqual(len(diag.parse_platform_series(rows,"ActiveMessages","Minimum",start,end)),15)
        rows[0]["timeseries"][0]["data"][0]["minimum"]=None
        self.assertEqual(len(diag.parse_platform_series(rows,"ActiveMessages","Minimum",start,end)),14)
        rows[0]["timeseries"][0]["metadatavalues"][0]["value"]="other"
        with self.assertRaises(diag.Unverified):
            diag.parse_platform_series(rows,"ActiveMessages","Minimum",start,end)

    def test_completion_metric_uses_exact_provider_contract(self):
        start,end=diag.broker_window(NOW)
        rows=[{"name":{"value":"CompleteMessage"},"timeseries":[{"metadatavalues":[{"name":{"value":"EntityName"},"value":"issueinvoicecommand"}],
              "data":[{"timeStamp":diag.iso(start+timedelta(minutes=i)),"total":0} for i in range(15)]}]}]
        with patch.object(diag,"azure",return_value=rows) as azure:
            self.assertEqual(15,len(diag.broker_metric("test",SUB,"CompleteMessage","Total",start,end)))
            self.assertIn("--metric",azure.call_args.args)
            self.assertEqual("CompleteMessage",azure.call_args.args[azure.call_args.args.index("--metric")+1])
            with self.assertRaises(diag.Unverified):
                diag.broker_metric("test",SUB,"CompletedMessages","Total",start,end)
            self.assertEqual(1,azure.call_count)

    def test_application_query_refuses_partial_or_ambiguous_success(self):
        component={"id":f"/subscriptions/{SUB}/resourceGroups/rg-niobium-invoicing-test/providers/Microsoft.Insights/components/niobiuminvoicing-appi-test","app":str(uuid4())}
        rows=[[diag.iso(START),1,5,1,0,0]]
        with patch.object(diag,"azure",side_effect=[component,dict(errorCode=None,tableCount=1,rows=rows)]) as azure:
            self.assertEqual(1,len(diag.processing_bins("test",SUB,START,END)))
            self.assertIn("errorCode:error.code",azure.call_args.args[-1])
        for bad in (dict(errorCode="PartialError",tableCount=1,rows=rows),dict(errorCode=None,tableCount=2,rows=rows),
                    dict(errorCode=None,tableCount=0,rows=None)):
            with patch.object(diag,"azure",side_effect=[component,bad]):
                with self.assertRaises(diag.Unverified):
                    diag.processing_bins("test",SUB,START,END)

    def test_selected_subscription_and_tenant_before_any_other_read(self):
        env=dict(DIAGNOSTIC_ENVIRONMENT="test",DIAGNOSTIC_SUBSCRIPTION_ID=SUB,DIAGNOSTIC_TENANT_ID=TENANT)
        with patch.object(diag,"azure",return_value={"id":SUB,"tenant":TENANT}) as azure:
            self.assertEqual(diag.selected_tier(env),("test",SUB))
            azure.assert_called_once()
            with self.assertRaises(diag.Unverified):
                diag.selected_tier(env|dict(DIAGNOSTIC_SUBSCRIPTION_ID=str(uuid4())))
        with patch.object(diag,"azure") as azure:
            with self.assertRaises(diag.Unverified):
                diag.selected_tier(env|dict(DIAGNOSTIC_ENVIRONMENT="other"))
            azure.assert_not_called()

    def test_run_publishes_only_sanitized_aggregate_even_if_one_dependency_denied(self):
        with patch.object(diag,"selected_tier",return_value=("prod",SUB)),patch.object(diag.delivery,"deployed_identity",return_value=HEALTH),\
                patch.object(diag,"queue_snapshot",return_value=QUEUE|dict(dead=7654321,active=1234567)),\
                patch.object(diag,"processing_bins",side_effect=diag.Unverified("Azure read permission denied")),\
                patch.object(diag,"broker_metric",return_value={}),redirect_stdout(StringIO()) as output:
            self.assertEqual(diag.main({"DIAGNOSTIC_MINUTES":"30"}),1)
            result=json.loads(output.getvalue())
            self.assertIn("dead_letter_backlog",result["signals"])
            self.assertEqual(result["unavailable"],[{"phase":"processing_telemetry","reason":"Azure read permission denied"}])
            self.assertNotIn(SUB,output.getvalue())
            self.assertNotIn(TENANT,output.getvalue())
            self.assertNotIn("7654321",output.getvalue())
            self.assertNotIn("1234567",output.getvalue())
            self.assertNotIn("broker",result)
            self.assertEqual(result["brokerCoverage"],"incomplete")
