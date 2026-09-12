"""Compile release-owned modules without copying source or Python bytecode."""
import argparse
import ast
import json
import marshal
import os
from pathlib import Path
import shutil
import subprocess
import sys
import types

SOURCE = Path(__file__).resolve().parents[2]
PROJECT = SOURCE.parent.parent
BASELINE = PROJECT / "publish" / "20260905_180510_v54_双向波形与突变异音检测"
TRAIN = PROJECT / "train" / "推理包"
NI = Path(r"E:\PyCharmMiscProject\NI模型训练")
STAGE = SOURCE / "build" / "native_v55"


def canonical(code):
    return (code.co_code, code.co_names, code.co_varnames,
            tuple(canonical(x) if isinstance(x, types.CodeType) else x for x in code.co_consts))


def check_source(source, bytecode, optimize=0):
    actual = canonical(compile(source.read_text(encoding="utf-8-sig"), str(source), "exec", optimize=optimize))
    expected = canonical(marshal.loads(bytecode.read_bytes()[16:]))
    if actual != expected:
        raise RuntimeError(f"Source differs from validated release: {source}")


class Adapt(ast.NodeTransformer):
    def visit_FunctionDef(self, node):
        if node.name == "load_module":
            return ast.parse("def load_module(module_name, path):\n    import importlib\n    return importlib.import_module(path.stem)\n").body[0]
        if node.name == "make_infer_script":
            return ast.parse("def make_infer_script(package_dir):\n    raise RuntimeError('Compiled package export is required')\n").body[0]
        return self.generic_visit(node)

    def visit_Constant(self, node):
        names = {"tdms_ch1_pair_six_band_svm.joblib": "model.joblib",
                 "best_epoch_weights.pth": "model.pth",
                 "TDMS_ch1_正反转六段阈值_独立推理包": "异常指数模型",
                 "正在复制模型、脚本和示例数据": "正在整理模型和示例数据"}
        if isinstance(node.value, str) and node.value in names:
            return ast.copy_location(ast.Constant(names[node.value]), node)
        return node


def stage_source(source, target):
    target.parent.mkdir(parents=True, exist_ok=True)
    tree = Adapt().visit(ast.parse(source.read_text(encoding="utf-8-sig")))
    target.write_text(ast.unparse(ast.fix_missing_locations(tree)) + "\n", encoding="utf-8")


def build(kind, current_inspection_service=False):
    directory = STAGE / kind / "source"
    directory.mkdir(parents=True, exist_ok=True)
    out = STAGE / kind / "binary"
    out.mkdir(exist_ok=True)
    modules = []
    packages = []
    if kind == "index":
        original = TRAIN / "84_TDMS_ch1_正反转六段阈值_便携推理包_V5_时域增强"
        for bytecode in (BASELINE / original.name).glob("*.pyc"):
            source = original / bytecode.with_suffix(".py").name
            check_source(source, bytecode, 2)
            stage_source(source, directory / source.name)
            modules.append(source.stem)
    elif kind == "training":
        original = Path(r"C:\brc_pyc_stage_v24_2205\TrainingPipeline")
        for bytecode in (BASELINE / "TrainingPipeline").glob("*.pyc"):
            source = original / bytecode.with_suffix(".py").name
            check_source(source, bytecode)
            stage_source(source, directory / source.name)
            modules.append(source.stem)
    else:
        for name in ["detr_preprocessing", "detr_r101_service"]:
            source = SOURCE / "tools" / "DetrR101" / (name + ".py")
            # V58 changes only workbook persistence; all model/preprocessing sources retain the baseline audit.
            if name != "detr_r101_service" or not current_inspection_service:
                check_source(source, BASELINE / "DETR_R101_20260905" / (name + ".pyc"))
            stage_source(source, directory / source.name)
            modules.append(name)
        source = TRAIN / "76_TDMS_ch1_STFT_RTDETR_全流程推理打包" / "tdms_to_wav.py"
        check_source(source, BASELINE / "DETR_R101_20260905" / "tdms_to_wav.pyc")
        stage_source(source, directory / source.name)
        modules.append(source.stem)
        for package in ["nets", "utils"]:
            for bytecode in (BASELINE / "DETR_R101_20260905" / package).glob("*.pyc"):
                source = NI / package / bytecode.with_suffix(".py").name
                check_source(source, bytecode)
                stage_source(source, directory / package / source.name)
            packages.append(package)
    wrapper = directory / (kind + "_runtime.py")
    shutil.copy2(Path(__file__).with_name("runtime_entry.py"), wrapper)
    command = [sys.executable, "-m", "nuitka", "--mode=module", "--nofollow-imports",
               "--assume-yes-for-downloads", "--no-pyi-file", "--jobs=4",
               "--output-dir=" + str(out), "--report=" + str(STAGE / kind / "compile.xml"),
               *["--include-module=" + module for module in modules],
               *["--include-package=" + package for package in packages], str(wrapper)]
    env = dict(os.environ, PYTHONIOENCODING="utf-8")
    subprocess.run(command, cwd=directory, env=env, check=True)
    print("NATIVE_OUTPUT=" + str(next(out.glob(kind + "_runtime*.pyd"))), flush=True)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("kind", choices=["index", "training", "inspection"])
    parser.add_argument("--current-inspection-service", action="store_true")
    parser.add_argument("--stage", type=Path)
    args = parser.parse_args()
    if args.stage:
        STAGE = args.stage.resolve()
    build(args.kind, args.current_inspection_service)
