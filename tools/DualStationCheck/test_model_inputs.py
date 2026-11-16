"""Validate C#-generated synthetic CH2 TDMS against the original V69 model service."""
import json
import os
from pathlib import Path
import subprocess
import sys
import unittest

import numpy as np
from nptdms import TdmsFile

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "build/dual_station_debug/model_fixture"
BASELINE = Path(os.environ.get("JIEHE_V69_BASELINE", ROOT.parents[1] / "publish/20260923_153201_v69_稳定算法对照版"))


def files(station, model=False):
    folder = FIXTURE / (station + "工位")
    if model:
        folder /= "模型输入"
    return [next(folder.glob("*" + direction + ".tdms")) for direction in ("正转", "反转")]


class ModelInputTests(unittest.TestCase):
    def test_original_b_retains_physical_ch2(self):
        for path in files("B"):
            data = TdmsFile.read(path)
            self.assertEqual(["ch2"], [c.name for c in data["Motor"].channels()])
            channel = data["Motor"]["ch2"]
            self.assertEqual(2, channel.properties["source_channel_id"])
            self.assertEqual("B", channel.properties["station"])
            self.assertEqual(153600, len(channel))
            self.assertEqual("g", channel.properties["unit_string"])

    def test_legacy_alias_preserves_samples_and_provenance(self):
        for raw, alias in zip(files("B"), files("B", model=True)):
            original = TdmsFile.read(raw)["Motor"]["ch2"]
            adapted = TdmsFile.read(alias)["Motor"]["ch1"]
            self.assertTrue(np.array_equal(original[:], adapted[:]))
            self.assertEqual(2, adapted.properties["source_channel_id"])
            self.assertEqual("ch2", adapted.properties["device_ch_name"])
            self.assertEqual("B", adapted.properties["station"])

    def test_original_native_svm_accepts_b_and_matches_same_a_signal(self):
        requests = []
        for paths in (files("A"), files("B", model=True)):
            requests.append(json.dumps({"forward_tdms": str(paths[0]), "reverse_tdms": str(paths[1]), "default_sample_rate": 51200}))
        process = subprocess.run([sys.executable, "-u", "-c", "import index_runtime; raise SystemExit(index_runtime.run('serve'))"],
                                 cwd=BASELINE / "AnomalyModel", input="\n".join(requests) + "\n",
                                 capture_output=True, text=True, encoding="utf-8", timeout=90)
        self.assertEqual(0, process.returncode, process.stderr)
        answers = [json.loads(line) for line in process.stdout.splitlines() if line.startswith("{")]
        results = [answer for answer in answers if "ok" in answer]
        self.assertEqual(2, len(results), process.stdout)
        for answer in results:
            self.assertTrue(answer["ok"], answer)
        self.assertEqual(results[0]["result"], results[1]["result"])
        self.assertAlmostEqual(results[0]["score"], results[1]["score"], places=10)


if __name__ == "__main__":
    unittest.main(verbosity=2)
