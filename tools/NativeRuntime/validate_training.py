"""Isolated training/export smoke test with a shortened search, not an accuracy test."""
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

root = Path(__file__).resolve().parents[2]
work = root / "build" / "native_v55" / ("training_check_" + datetime.now().strftime("%H%M%S"))
data = work / "data"
runtime = work / "runtime"
output = work / "output"
for directory in (data, runtime):
    directory.mkdir(parents=True, exist_ok=True)
for binary in (root / "build" / "native_v55" / "package" / "TrainingRuntime").glob("*.pyd"):
    shutil.copy2(binary, runtime / binary.name)
original = root.parent.parent / "data" / "2026_09_02"
for index, label in enumerate(("OK", "NG")):
    selected = 0
    for forward in sorted(original.glob(label + "_*正转*.tdms")):
        prefix = forward.name.split("_正转")[0]
        reverse = next(original.glob(prefix + "_反转*.tdms"), None)
        if reverse is None:
            continue
        for direction, path in (("正转", forward), ("反转", reverse)):
            shutil.copy2(path, data / f"{label}_Test_{20260905}_{index:02d}{selected:02d}00_{direction}.tdms")
        selected += 1
        if selected == 4:
            break
    assert selected == 4
env = dict(os.environ, PYTHONIOENCODING="utf-8", PYTHONUTF8="1")
code = ("import training_runtime; import train_tdms_ch1_pair_svm as m; "
        "specs=m.candidate_specs(); m.candidate_specs=lambda:specs[:1]; "
        "m.threshold_candidates=lambda scores:[0.0]; raise SystemExit(training_runtime.run('train'))")
command = [sys.executable, "-u", "-c", code, "--input-dir", str(data),
           "--output-dir", str(output), "--default-sample-rate", "51200", "--test-size", "0.25"]
result = subprocess.run(command, cwd=runtime, env=env, capture_output=True, text=True, encoding="utf-8", timeout=600)
(work / "training.log").write_text(result.stdout + "\n" + result.stderr, encoding="utf-8")
if result.returncode:
    print(result.stderr[-4000:])
    raise SystemExit(result.returncode)
assert (output / "model.joblib").is_file()
exported = output / "异常指数模型"
assert len(list(exported.glob("*.pyd"))) == 1
assert not [p for p in exported.rglob("*") if p.suffix in (".py", ".pyc", ".cs", ".bat", ".ps1")]
summary = json.loads((output / "运行摘要.json").read_text(encoding="utf-8"))
assert summary["ok_verify"] == "成功" and summary["ng_verify"] == "成功", summary
print("PASS: native training finishes; exported model can infer both examples; no source or bytecode exported")
