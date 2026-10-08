"""Verify the delivered V69 native services, without connecting any hardware."""
import argparse
import importlib
import importlib.metadata
import json
import os
from pathlib import Path
import queue
import struct
import subprocess
import sys
import tempfile
import threading


def kill_owned_process(process):
    if os.name == "nt":
        subprocess.run([str(Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"),
                        "/PID", str(process.pid), "/T", "/F"],
                       capture_output=True, timeout=15, creationflags=subprocess.CREATE_NO_WINDOW)
    if process.poll() is None:
        process.kill()
    process.wait(timeout=10)


def service_ready(app, folder, module, command, timeout=120):
    env = dict(os.environ, PYTHONUTF8="1", PYTHONIOENCODING="utf-8")
    code = f"import {module}; raise SystemExit({module}.run('{command}'))"
    with tempfile.TemporaryFile(mode="w+b") as errors:
        process = subprocess.Popen([sys.executable, "-u", "-c", code], cwd=app / folder,
                                   env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                   stderr=errors, text=True, encoding="utf-8",
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        lines = queue.Queue()
        reader = threading.Thread(target=lambda: lines.put(process.stdout.readline()), daemon=True)
        reader.start()
        try:
            try:
                line = lines.get(timeout=timeout)
            except queue.Empty:
                raise RuntimeError(f"{folder}: model warmup timed out ({timeout}s)")
            if not line:
                process.wait(timeout=10)
                errors.seek(0)
                raise RuntimeError(f"{folder}: {errors.read().decode('utf-8', 'replace')[-6000:]}")
            result = json.loads(line)
            if result.get("ready") is not True:
                raise RuntimeError(f"{folder}: {result}")
            if not Path(result.get("model_file", "")).is_file():
                raise RuntimeError(f"{folder}: missing loaded model")
            print("PASS " + folder + " model warmup: " + json.dumps(result, ensure_ascii=False), flush=True)
            process.stdin.close()
            process.wait(timeout=15)
            if process.returncode:
                raise RuntimeError(f"{folder}: service exit={process.returncode}")
        finally:
            if process.poll() is None:
                kill_owned_process(process)
            process.stdout.close()
            if not process.stdin.closed:
                process.stdin.close()
            reader.join(timeout=2)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--app", type=Path)
    parser.add_argument("--accelerator", choices=["cpu", "cu128", "auto"], default="auto")
    args = parser.parse_args()
    if sys.version_info[:2] != (3, 10) or struct.calcsize("P") != 8:
        raise RuntimeError("Python 3.10 x64 required")
    print("PASS Python 3.10 x64: " + sys.executable, flush=True)
    imports = {"scikit-learn": "sklearn", "Pillow": "PIL"}
    for line in Path(__file__).with_name("requirements-v69.txt").read_text().splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        name, expected = line.split("==")
        actual = importlib.metadata.version(name)
        if actual != expected:
            raise RuntimeError(f"{name}: expected {expected}, got {actual}")
        importlib.import_module(imports.get(name, name))
    import torch
    import torchvision
    if torch.__version__.split("+")[0] != "2.11.0" or torchvision.__version__.split("+")[0] != "0.26.0":
        raise RuntimeError("PyTorch / torchvision version mismatch")
    if args.accelerator == "cu128" and not torch.cuda.is_available():
        raise RuntimeError("CUDA was selected but is unavailable; check NVIDIA driver or use CPU")
    if args.accelerator == "cpu" and torch.version.cuda is not None:
        raise RuntimeError("CPU was selected but CUDA wheels were found")
    # Exercise the operator shared by torch/torchvision, not imports alone.
    device = "cuda" if torch.cuda.is_available() else "cpu"
    boxes = torch.tensor([[0., 0., 1., 1.]], device=device)
    assert torchvision.ops.nms(boxes, torch.tensor([.9], device=device), .5).numel() == 1
    print(f"PASS dependencies and torch operators; device={device}", flush=True)
    if args.app is None:
        print("TOTAL=2 PASS=2 FAIL=0; model files not supplied; hardware not tested", flush=True)
        return
    service_ready(args.app, "AnomalyModel", "index_runtime", "serve")
    service_ready(args.app, "ImpactModel", "inspection_runtime", "detect")
    training = subprocess.run([sys.executable, "-c", "import training_runtime; training_runtime.run('train')", "--help"],
                              cwd=args.app / "TrainingRuntime", capture_output=True, text=True,
                              encoding="utf-8", errors="replace", timeout=60,
                              env=dict(os.environ, PYTHONUTF8="1", PYTHONIOENCODING="utf-8"),
                              creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if training.returncode:
        raise RuntimeError("Training component import failed: " + training.stderr[-6000:])
    print("PASS training component command entry (no training performed)", flush=True)
    print("TOTAL=5 PASS=5 FAIL=0; hardware not tested", flush=True)


if __name__ == "__main__":
    main()
