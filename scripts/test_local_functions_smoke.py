"""Bound the synthetic local smoke runner's failure/cancellation cleanup."""

import importlib.util
import os
from pathlib import Path
import signal
import sys
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location(
    "local_functions_smoke", Path(__file__).with_name("local-functions-smoke.py"))
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)


@unittest.skipUnless(os.name == 'posix', 'The Functions smoke runner uses POSIX process groups.')
class ProcessCleanupTests(unittest.TestCase):
    def test_failed_start_reaps_the_process(self):
        with tempfile.TemporaryDirectory() as temporary:
            command = [sys.executable, "-c", "import time; time.sleep(60)"]
            with self.assertRaisesRegex(RuntimeError, "Synthetic host did not become ready"):
                with smoke.run_process(command, Path(temporary), {}, "host.log") as process:
                    # Force the startup deadline without a 45-second real-time wait.
                    with patch.object(smoke.time, "monotonic", side_effect=[0.0, 46.0]):
                        smoke.wait_for_start(process, lambda: False, "Synthetic host")
            self.assertIsNotNone(process.poll())

    def test_cancellation_after_start_reaps_the_process(self):
        with tempfile.TemporaryDirectory() as temporary:
            command = [sys.executable, "-c", "import time; time.sleep(60)"]
            with patch.object(smoke, "termination_signal", None):
                with self.assertRaises(SystemExit) as interrupted:
                    with smoke.run_process(command, Path(temporary), {}, "host.log") as process:
                        smoke.request_termination(signal.SIGTERM, None)
                        smoke.check_for_termination()
                self.assertEqual(interrupted.exception.code, 128 + signal.SIGTERM)
            self.assertIsNotNone(process.poll())

    def test_cancelled_before_start_does_not_create_process(self):
        with tempfile.TemporaryDirectory() as temporary:
            with patch.object(smoke, "termination_signal", signal.SIGINT):
                with patch.object(smoke.subprocess, "Popen") as create:
                    with self.assertRaises(SystemExit):
                        with smoke.run_process(["never-start"], Path(temporary), {}, "host.log"):
                            self.fail("A cancelled process was started.")
                    create.assert_not_called()


if __name__ == "__main__":
    unittest.main()
