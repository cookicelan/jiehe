import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

import joblib
import numpy as np

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "SvmRuntime"))
import memory_service


class MemorySvmTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.payload = joblib.load(ROOT / "SvmRuntime/models/model.joblib")
        cls.rate = 51200
        time = np.arange(cls.rate * 3) / cls.rate
        cls.forward = .12 * np.sin(2 * np.pi * 800 * time) + .03 * np.sin(2 * np.pi * 3200 * time)
        cls.reverse = .10 * np.sin(2 * np.pi * 950 * time) + .02 * np.sin(2 * np.pi * 3400 * time)

    def test_matches_original_v69_native_service(self):
        # Independent legacy entry point reads actual synthetic TDMS files; new entry consumes memory.
        from nptdms import ChannelObject, TdmsWriter
        legacy = ROOT.parents[1] / "publish/20260923_153201_v69_稳定算法对照版/AnomalyModel"
        self.assertTrue(legacy.is_dir(), "Explicit original V69 package required for this comparison")
        with tempfile.TemporaryDirectory(prefix="jiehe-svm-fixture-") as folder:
            paths = []
            for name, data in (("正转", self.forward), ("反转", self.reverse)):
                path = Path(folder) / (name + ".tdms")
                with TdmsWriter(path) as writer:
                    writer.write_segment([ChannelObject("Motor", "ch1", data, properties={"wf_increment": 1/self.rate, "unit_string": "g"})])
                paths.append(str(path))
            request = json.dumps({"forward_tdms": paths[0], "reverse_tdms": paths[1], "default_sample_rate": self.rate}) + "\n"
            process = subprocess.run([sys.executable, "-u", "-c", "import index_runtime; raise SystemExit(index_runtime.run('serve'))"],
                                     cwd=legacy, input=request, capture_output=True, text=True, encoding="utf-8", timeout=90)
            self.assertEqual(0, process.returncode, process.stderr)
            expected = json.loads(process.stdout.strip().splitlines()[-1])
            self.assertTrue(expected["ok"], expected)
        actual = memory_service.classify(self.payload, self.forward, self.reverse, self.rate)
        self.assertEqual(expected["result"], actual["result"])
        self.assertAlmostEqual(expected["score"], actual["score"], places=10)

    def test_rejects_short_capture(self):
        with self.assertRaises(ValueError):
            memory_service.classify(self.payload, self.forward[:-5], self.reverse, self.rate)

    def test_rejects_nonfinite_input(self):
        values = self.forward.copy()
        values[0] = np.nan
        with self.assertRaises(ValueError):
            memory_service.classify(self.payload, values, self.reverse, self.rate)

    def test_rejects_invalid_sample_rate(self):
        with self.assertRaises(ValueError):
            memory_service.classify(self.payload, self.forward, self.reverse, float("nan"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
