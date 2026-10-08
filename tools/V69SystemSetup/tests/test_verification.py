import importlib.util
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("verification", Path(__file__).resolve().parents[1] / "verify_runtime.py")
verification = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verification)


class ServiceChecks(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="V69 Chinese path ")
        self.root = Path(self.temp.name)
        self.service = self.root / "Service"
        self.service.mkdir()
        self.model = self.service / "model.bin"
        self.model.write_bytes(b"synthetic fixture")

    def tearDown(self):
        self.temp.cleanup()

    def module(self, code):
        (self.service / "fake_runtime.py").write_text("import json,sys,time\ndef run(command):\n" +
                                                     "\n".join("    " + line for line in code.splitlines()), encoding="utf-8")

    def ready(self, timeout=5):
        return verification.service_ready(self.root, "Service", "fake_runtime", "serve", timeout)

    def test_success(self):
        self.module(f"print(json.dumps({{'ready':True,'model_file':{str(self.model)!r}}}),flush=True)\nreturn 0")
        self.ready()

    def test_false_ready(self):
        self.module("print(json.dumps({'ready':False}),flush=True)")
        with self.assertRaisesRegex(RuntimeError, "False"):
            self.ready()

    def test_missing_model(self):
        self.module("print(json.dumps({'ready':True,'model_file':'missing.bin'}),flush=True)")
        with self.assertRaisesRegex(RuntimeError, "missing loaded model"):
            self.ready()

    def test_no_reply_reports_error(self):
        self.module("raise RuntimeError('mock-load-error')")
        with self.assertRaisesRegex(RuntimeError, "mock-load-error"):
            self.ready()

    def test_timeout_kills_child(self):
        self.module("time.sleep(60)")
        with self.assertRaisesRegex(RuntimeError, "timed out"):
            self.ready(timeout=.2)

    def test_bad_json(self):
        self.module("print('not json',flush=True)")
        with self.assertRaises(ValueError):
            self.ready()

    def test_failure_after_ready(self):
        self.module(f"print(json.dumps({{'ready':True,'model_file':{str(self.model)!r}}}),flush=True)\nreturn 8")
        with self.assertRaisesRegex(RuntimeError, "exit=8"):
            self.ready()


if __name__ == "__main__":
    unittest.main(verbosity=2)
