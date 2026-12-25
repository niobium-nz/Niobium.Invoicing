import importlib.util
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from uuid import uuid4
from unittest.mock import Mock, MagicMock

SPEC = importlib.util.spec_from_file_location("incident_operator", Path(__file__).with_name("private-incident-operator.py"))
operator = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(operator)


class PrivateIncidentOperatorTests(unittest.TestCase):
    def setUp(self):
        self.biller = str(uuid4())
        self.group = str(uuid4())
        self.tenant = str(uuid4())
        self.commit = "a" * 40
        self.inputs = {"environment": "test", "reference": "123@" + self.biller}
        self.env = {"AZURE_TENANT_ID": self.tenant, "INCIDENT_DEFAULT_MANAGEMENT_GROUP": self.group}
        self.report = {"status": "classified", "report": {
            "observation": "Stable", "preparation": "Ready", "operation": "Completed", "lines": "Verified",
            "delivery": "NotRequested", "nextAction": "None"}}

    def test_private_default_branch_only(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "event.json"
            env = {"GITHUB_EVENT_PATH": str(path), "GITHUB_REPOSITORY": operator.PRIVATE_REPOSITORY,
                   "GITHUB_REF": "refs/heads/main", "GITHUB_EVENT_NAME": "workflow_dispatch"}
            base = {"repository": {"full_name": operator.PRIVATE_REPOSITORY, "private": True}, "inputs": self.inputs}
            path.write_text(json.dumps(base))
            self.assertEqual(operator.current_dispatch(env), self.inputs)
            for changed in ({"GITHUB_REPOSITORY": "niobium-nz/Niobium.Invoicing"},
                            {"GITHUB_EVENT_NAME": "push"}, {"GITHUB_REF": "refs/heads/feature/test"}):
                with self.assertRaises(ValueError):
                    operator.current_dispatch({**env, **changed})
            base["repository"]["private"] = False
            path.write_text(json.dumps(base))
            with self.assertRaises(ValueError):
                operator.current_dispatch(env)

    def test_one_exact_reference_and_explicit_or_default_group(self):
        invoice = operator.target(self.inputs, self.env, self.commit)
        self.assertEqual(invoice["invoiceId"], 123)
        self.assertEqual(invoice["managementGroup"], self.group)
        op = str(uuid4())
        alternate = str(uuid4())
        operation = operator.target({"environment": "prod", "management_group": alternate,
                                     "reference": op + "@" + self.biller}, self.env, self.commit)
        self.assertEqual(operation["operationId"], op)
        self.assertNotIn("invoiceId", operation)
        self.assertEqual(operation["managementGroup"], alternate)
        for ref in ("0@" + self.biller, "123", "1@" + self.biller + "@x", "9223372036854775808@" + self.biller,
                    "1@invalid", "1@00000000-0000-0000-0000-000000000000"):
            with self.assertRaises(ValueError):
                operator.target({**self.inputs, "reference": ref}, self.env, self.commit)
        with self.assertRaises(ValueError):
            operator.target(self.inputs, self.env, "main")

    def test_release_pins_exact_tier_https_and_never_accepts_redirect_or_wrong_abi(self):
        opener = MagicMock()
        response = opener.open.return_value.__enter__.return_value
        response.status = 200
        response.geturl.return_value = operator.HOSTS["test"] + "/health"
        body = {"status": "ready", "billeeWireVersion": 2, "privatePersistenceVersion": 1, "commit": self.commit}
        response.read.return_value = json.dumps(body).encode()
        self.assertEqual(operator.current_release("test", opener), self.commit)
        self.assertEqual(opener.open.call_args.args[0].full_url, operator.HOSTS["test"] + "/health")
        response.geturl.return_value = operator.HOSTS["prod"] + "/health"
        with self.assertRaises(ValueError):
            operator.current_release("test", opener)
        response.geturl.return_value = operator.HOSTS["test"] + "/health"
        for bad in ({"commit": "main"}, {"privatePersistenceVersion": 99}, {"status": "starting"}):
            response.read.return_value = json.dumps({**body, **bad}).encode()
            with self.assertRaises(ValueError):
                operator.current_release("test", opener)

    def test_private_stdin_no_target_arguments_and_fixed_report_only(self):
        runner = Mock(return_value=subprocess.CompletedProcess([], 0, stdout=json.dumps(self.report).encode(), stderr=b"ignored private detail"))
        observed = operator.invoke(self.inputs, self.env, self.commit, Path("/fictional/worker.dll"), runner)
        self.assertEqual(observed, self.report)
        args, kwargs = runner.call_args
        self.assertEqual(args[0], ["dotnet", "/fictional/worker.dll", "diagnose-invoice"])
        self.assertNotIn(self.biller, " ".join(args[0]))
        self.assertEqual(json.loads(kwargs["input"])["biller"], self.biller)
        for value in ({**self.report, "name": "private fixture"},
                      {"status": "classified", "report": {**self.report["report"], "delivery": "arbitrary value"}},
                      {"status": "classified", "report": {**self.report["report"], "observation": "ConcurrentChange"}},
                      {"status": "storage_unavailable", "report": self.report["report"]}):
            with self.assertRaises(ValueError):
                operator.safe_report(json.dumps(value).encode())
        with self.assertRaises(ValueError):
            operator.safe_report(b'{"status":"classified","status":"storage_unavailable"}')

    def test_ambiguous_result_does_not_become_success(self):
        runner = Mock(return_value=subprocess.CompletedProcess([], 0, stdout=b'{"status":"storage_unavailable"}', stderr=b"private"))
        with self.assertRaises(ValueError):
            operator.invoke(self.inputs, self.env, self.commit, Path("/fictional/worker.dll"), runner)
        good = {"status": "inconclusive", "report": {**self.report["report"], "observation": "ConcurrentChange"}}
        runner.return_value = subprocess.CompletedProcess([], 1, stdout=json.dumps(good).encode(), stderr=b"")
        self.assertEqual(operator.invoke(self.inputs, self.env, self.commit, Path("/fictional/worker.dll"), runner), good)

