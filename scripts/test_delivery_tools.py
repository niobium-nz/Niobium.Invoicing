import contextlib
import importlib.util
import io
import os
from pathlib import Path
import signal
import tempfile
import unittest
from unittest.mock import call, patch


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).parent / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


coverage = load("coverage_gate", "check-coverage.py")
resources = load("resources", "test-resources.py")
local_smoke = load("local_functions_smoke", "local-functions-smoke.py")


@unittest.skipUnless(os.name == "posix", "Uses POSIX process groups")
class LocalFunctionsSmokeTests(unittest.TestCase):
    def test_sigterm_during_launch_cleans_up_the_new_process_group(self):
        with (
            tempfile.TemporaryDirectory() as directory,
            patch.object(local_smoke.subprocess, "Popen") as start,
            patch.object(local_smoke.os, "killpg") as stop,
            patch.object(local_smoke, "termination_signal", None),
        ):
            process = start.return_value
            process.pid = 42

            def launch(*_args, **_kwargs):
                local_smoke.request_termination(signal.SIGTERM, None)
                return process

            start.side_effect = launch
            with self.assertRaises(SystemExit) as stopped:
                with local_smoke.run_process(["worker"], Path(directory), {}, "worker.log"):
                    self.fail("The startup cancellation should stop the checks")

        self.assertEqual(stopped.exception.code, 128 + signal.SIGTERM)
        self.assertEqual(stop.call_args_list, [
            call(process.pid, signal.SIGTERM),
            call(process.pid, signal.SIGKILL),
        ])

    def test_sigterm_during_cleanup_cannot_leave_workers_behind(self):
        with (
            tempfile.TemporaryDirectory() as directory,
            patch.object(local_smoke.subprocess, "Popen") as start,
            patch.object(local_smoke.os, "killpg") as stop,
            patch.object(local_smoke, "termination_signal", None),
        ):
            process = start.return_value
            process.pid = 42
            process.wait.return_value = -signal.SIGTERM
            stop.side_effect = lambda *_: local_smoke.request_termination(signal.SIGTERM, None)
            with local_smoke.run_process(["worker"], Path(directory), {}, "worker.log"):
                pass
            with self.assertRaises(SystemExit) as stopped:
                local_smoke.check_for_termination()

        self.assertEqual(stopped.exception.code, 128 + signal.SIGTERM)
        self.assertEqual(stop.call_args_list, [
            call(process.pid, signal.SIGTERM),
            call(process.pid, signal.SIGKILL),
        ])


class CoverageGateTests(unittest.TestCase):
    def report(self, directory, filename, hits, names=None):
        packages = []
        for name in names or sorted(coverage.PROJECTS):
            lines = "".join(f'<line number="{index + 1}" hits="{count}" />' for index, count in enumerate(hits))
            packages.append(f'<package name="{name}"><classes><class filename="/runner/src/{name}/Flow.cs"><lines>{lines}</lines></class>'
                            f'<class filename="/runner/src/{name}/obj/Generated.cs"><lines><line number="1" hits="0" /></lines></class></classes></package>')
        path = Path(directory) / filename
        path.write_text('<coverage><packages>' + ''.join(packages) + '</packages></coverage>')
        return path

    def test_union_complementary_suites_without_double_counting_or_generated_sources(self):
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()):
            first = self.report(directory, "unit.xml", [1, 0])
            second = self.report(directory, "integration.xml", [0, 1])
            result = coverage.collect([first, second, first])
            self.assertTrue(all(len(lines) == 2 and all(lines.values()) for lines in result.values()))
            self.assertEqual(coverage.main([first, second]), 0)

    def test_missing_module_or_below_threshold_fails(self):
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()):
            low = self.report(directory, "low.xml", [1, 0])
            missing = self.report(directory, "missing.xml", [1], ["Niobium.Invoicing.Core"])
            self.assertEqual(coverage.main([low]), 1)
            self.assertEqual(coverage.main([missing]), 1)
            self.assertEqual(coverage.main([]), 1)


class ResourceBoundaryTests(unittest.TestCase):
    def test_non_test_environments_fail_before_any_cloud_call(self):
        for name in ["prod", "dev", ""]:
            with patch.dict(os.environ, {"AZURE_ENV_NAME": name}), patch.object(resources, "azure") as azure:
                with self.assertRaisesRegex(ValueError, "only in the test environment"):
                    resources.main()
                azure.assert_not_called()

    def test_configuration_preserves_existing_keys_through_generic_settings(self):
        with tempfile.TemporaryDirectory() as directory:
            target = Path(directory) / "env"
            with patch.dict(os.environ, {"AZURE_ENV_NAME": "test", "APP_SHORT_NAME": "niobiuminvoicing",
                                        "AZURE_RESOURCE_GROUP": "synthetic-test", "GITHUB_ENV": str(target)}), \
                    patch("sys.argv", ["test-resources.py", "configure"]), \
                    patch.object(resources, "azure", side_effect=["existing-test-signing-key", "existing-test-storage-key"]) as azure, \
                    contextlib.redirect_stdout(io.StringIO()) as log:
                resources.main()
                values = dict(line.split("=", 1) for line in target.read_text().splitlines())
                self.assertEqual(values, {
                    "APPSETTING_KV_IDENTITYSERVICEOPTIONS__ACCESSTOKENSECRET": "existing-test-signing-key",
                    "APPSETTING_KV_STORAGETABLEOPTIONS__KEY": "existing-test-storage-key",
                })
                self.assertEqual(log.getvalue().splitlines(), [
                    "::add-mask::existing-test-signing-key", "::add-mask::existing-test-storage-key"])
                self.assertEqual(azure.call_count, 2)
                self.assertEqual(azure.call_args_list[0].args[:3], ("keyvault", "secret", "show"))
                self.assertEqual(azure.call_args_list[1].args, (
                    "storage", "account", "keys", "list", "--resource-group", "synthetic-test",
                    "--account-name", "niobiuminvoicingstdtest", "--query", "[0].value"))

    def test_configuration_rejects_missing_runtime_storage_key(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.dict(os.environ, {"AZURE_ENV_NAME": "test", "APP_SHORT_NAME": "niobiuminvoicing",
                                        "AZURE_RESOURCE_GROUP": "synthetic-test", "GITHUB_ENV": str(Path(directory) / "env")}), \
                    patch("sys.argv", ["test-resources.py", "configure"]), \
                    patch.object(resources, "azure", side_effect=["existing-test-signing-key", ""]), \
                    contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaisesRegex(ValueError, "APPSETTING_KV_STORAGETABLEOPTIONS__KEY"):
                    resources.main()

    def test_exports_reject_missing_values_and_newline_injection(self):
        for value in ["", "a\nb", "a\rb"]:
            with self.assertRaises(ValueError):
                resources.export("SETTING", value)

    def test_credentials_read_existing_test_resources_without_cloud_mutations(self):
        with patch.dict(os.environ, {"AZURE_ENV_NAME": "test", "APP_SHORT_NAME": "niobiuminvoicing", "AZURE_RESOURCE_GROUP": "synthetic-test", "GITHUB_SHA": "a" * 40}), \
                patch("sys.argv", ["test-resources.py", "credentials"]), patch.object(resources, "export") as export, \
                patch.object(resources, "azure", side_effect=["niobiuminvoicing-func-test.azurewebsites.net",
                    "storage-key", "bus-connection", "signing-key"]) as azure:
            resources.main()
            self.assertEqual(azure.call_args_list[0].args[-1], "properties.defaultHostName")
            self.assertEqual(azure.call_count, 4)
            for call in azure.call_args_list:
                self.assertFalse({"create", "set", "delete", "post", "put", "patch"}.intersection(call.args))
            export.assert_any_call("TEST_EXPECTED_COMMIT", "a" * 40)
            export.assert_any_call("TEST_SIGNING_KEY", "signing-key", secret=True)

    def test_unexpected_function_hostname_stops_before_credentials_are_read(self):
        with patch.dict(os.environ, {"AZURE_ENV_NAME": "test", "APP_SHORT_NAME": "niobiuminvoicing", "AZURE_RESOURCE_GROUP": "synthetic-test"}), \
                patch("sys.argv", ["test-resources.py", "credentials"]), patch.object(resources, "azure", return_value="unrelated.azurewebsites.net") as azure:
            with self.assertRaisesRegex(ValueError, "Unexpected test function hostname"):
                resources.main()
            self.assertEqual(azure.call_count, 1)


if __name__ == "__main__":
    unittest.main()
