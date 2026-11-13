import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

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
                                     cwd=legacy, input=request, capture_output=True, text=True, encoding="utf-8", timeout=90,
                                     env={**os.environ, "PYTHONIOENCODING": "utf-8"})
            self.assertEqual(0, process.returncode, process.stderr)
            expected = json.loads(process.stdout.strip().splitlines()[-1])
            self.assertTrue(expected["ok"], expected)
        legacy_payload = joblib.load(legacy / "models/model.joblib")
        actual = memory_service.classify(legacy_payload, self.forward, self.reverse, self.rate)
        self.assertEqual(expected["result"], actual["result"])
        self.assertAlmostEqual(expected["score"], actual["score"], places=10)

    def test_bundled_model_has_normalized_64_input_contract(self):
        self.assertEqual("external_daily_OK_RMS_normalized", self.payload["input_domain"])
        self.assertEqual(32, len(self.payload["base_features"]))
        self.assertEqual(list(range(64)), list(self.payload["selected_columns"]))
        self.assertEqual(64, self.payload["model"].n_features_in_)
        self.assertEqual("none", self.payload["amplitude_normalization"])

    def test_custom_model_path_and_persistent_protocol(self):
        import base64
        with tempfile.TemporaryDirectory(prefix="jiehe-model-") as folder:
            payload = dict(self.payload)
            payload["six_band_thresholds"] = [-20, -10, 0, 10, 20]
            model_path = Path(folder) / "自定义模型.joblib"
            joblib.dump(payload, model_path)
            request = {"id": "first", "sample_rate": self.rate,
                       "forward": base64.b64encode(self.forward.astype("<f8").tobytes()).decode(),
                       "reverse": base64.b64encode(self.reverse.astype("<f8").tobytes()).decode()}
            requests = json.dumps(request) + "\n"
            request["id"] = "second"
            requests += json.dumps(request) + "\n"
            run = subprocess.run([sys.executable, "-X", "utf8", "-u", str(ROOT / "SvmRuntime/memory_service.py"), "--model", str(model_path)],
                                 input=requests, capture_output=True, text=True, encoding="utf-8", timeout=120)
            self.assertEqual(0, run.returncode, run.stderr)
            ready, first, second = [json.loads(line) for line in run.stdout.splitlines()]
            self.assertTrue(ready["ready"])
            self.assertEqual("first", first["id"])
            self.assertEqual("second", second["id"])
            self.assertTrue(first["ok"], first)
            self.assertEqual(payload["six_band_thresholds"], first["thresholds"])
            self.assertEqual(first["score"], second["score"])

    def test_feature_order_preserves_direction_and_uses_input_scale(self):
        class RecordingModel:
            def decision_function(self, matrix):
                np.testing.assert_allclose(matrix, [[2.0, 5.0, 4.0, 10.0]])
                return np.array([-1.0])
        payload = {"model": RecordingModel(), "base_features": ["mean", "double"],
                   "selected_columns": [0, 1, 2, 3], "six_band_thresholds": [-2, -1, 0, 1, 2]}
        def features(values, _):
            return {"mean": float(np.mean(values)), "double": float(np.mean(values)*2)}
        with patch.object(memory_service, "extract_all_indicators", side_effect=features):
            result = memory_service.classify(payload, np.full(3000, 2.0), np.full(3000, 5.0), 1000)
        self.assertEqual("OK", result["result"])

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

    def test_six_bands_and_exact_thresholds_keep_legacy_left_boundary(self):
        class ScoreModel:
            def __init__(self, score):
                self.score = score
            def decision_function(self, _):
                return np.array([self.score])
        cases = [(-3, "高置信OK", "OK"), (-2, "高置信OK", "OK"),
                 (-1.5, "倾向OK", "OK"), (-1, "倾向OK", "OK"),
                 (-0.5, "弱倾向OK", "OK"), (0, "弱倾向OK", "OK"),
                 (0.1, "弱倾向NG", "NG"), (1, "弱倾向NG", "NG"),
                 (1.1, "倾向NG", "NG"), (2, "倾向NG", "NG"), (3, "高置信NG", "NG")]
        with patch.object(memory_service, "extract_all_indicators", return_value={"feature": 0.0}):
            for score, band, verdict in cases:
                with self.subTest(score=score):
                    payload = {"model": ScoreModel(score), "base_features": ["feature"],
                               "selected_columns": [0, 1], "six_band_thresholds": [-2, -1, 0, 1, 2]}
                    result = memory_service.classify(payload, self.forward, self.reverse, self.rate)
                    self.assertEqual(band, result["band"])
                    self.assertEqual(verdict, result["result"])
                    self.assertEqual([-2, -1, 0, 1, 2], result["thresholds"])


if __name__ == "__main__":
    unittest.main(verbosity=2)
