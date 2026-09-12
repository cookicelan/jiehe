import importlib
import os
from pathlib import Path
import shutil
import subprocess
import sys


def export_package(package_dir, output_dir, model_file, final_param_rows, selected_rows,
                   six_summary_rows, count_rows, motor_rows):
    runtime = importlib.import_module("train_tdms_ch1_pair_svm")
    package_dir = Path(package_dir)
    package_dir.mkdir(parents=True, exist_ok=False)
    for name in ("models", "example_tdms", "outputs"):
        (package_dir / name).mkdir()
    native = next(Path(__file__).resolve().parent.glob("training_runtime*.pyd"))
    shutil.copy2(native, package_dir / native.name)
    shutil.copy2(model_file, package_dir / "models" / "model.joblib")
    ok = runtime.copy_example_pair(package_dir, motor_rows, "OK")
    ng = runtime.copy_example_pair(package_dir, motor_rows, "NG")
    (package_dir / "README.txt").write_text("请在软件的历史推理界面选择 models/model.joblib 使用此模型。\n", encoding="utf-8")
    return {"OK示例": [str(x) for x in ok] if ok else [], "NG示例": [str(x) for x in ng] if ng else []}


def verify_export(package_dir, pair, output_csv):
    if len(pair) != 2:
        return {"状态": "未找到示例"}
    code = "import training_runtime; raise SystemExit(training_runtime.run('infer'))"
    cmd = [sys.executable, "-u", "-c", code, *pair, "--output-csv", str(package_dir / "outputs" / output_csv)]
    env = dict(os.environ, PYTHONIOENCODING="utf-8")
    result = subprocess.run(cmd, cwd=package_dir, env=env, text=True, encoding="utf-8",
                            errors="replace", capture_output=True, timeout=180)
    return {"状态": "成功" if result.returncode == 0 else "失败",
            "returncode": result.returncode, "stdout": result.stdout, "stderr": result.stderr}


def run(command):
    if command == "train":
        module = importlib.import_module("train_tdms_ch1_pair_svm")
        module.make_package = export_package
        module.run_package_example = verify_export
    else:
        names = {"infer": "infer_tdms_ch1_pair_six_band", "serve": "six_band_infer_service",
                 "detect": "detr_r101_service", "verify": "verify_tdms_ch1_model",
                 "batch": "run_batch_infer_tdms_ch1_pairs"}
        module = importlib.import_module(names[command])
    return module.main()
