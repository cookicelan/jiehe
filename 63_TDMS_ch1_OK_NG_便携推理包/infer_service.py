#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Line-based inference service for C#.

Input: one JSON object per line on stdin:
  {"script":"infer_tdms_ch1_pair_balanced_best.py","forward_tdms":"...","reverse_tdms":"...","default_sample_rate":51200}

Output: one JSON object per line on stdout.
"""

from __future__ import annotations

import importlib.util
import contextlib
import json
import sys
from pathlib import Path


SCRIPT_DIR = Path(__file__).resolve().parent
COMMON_SCRIPT = SCRIPT_DIR / "infer_tdms_ch1_pair_ng_zero_miss.py"

spec = importlib.util.spec_from_file_location("tdms_pair_infer_common_service", COMMON_SCRIPT)
if spec is None or spec.loader is None:
    raise RuntimeError(f"Cannot import {COMMON_SCRIPT}")

common = importlib.util.module_from_spec(spec)
sys.modules["tdms_pair_infer_common_service"] = common
spec.loader.exec_module(common)

BALANCED_BEST_SCRIPT = "infer_tdms_ch1_pair_balanced_best.py"
NG_ZERO_MISS_SCRIPT = "infer_tdms_ch1_pair_ng_zero_miss.py"

BALANCED_BEST_CONFIG = common.InferenceConfig(
    standard_id="balanced_best",
    standard_name="综合最优标准：训练集和测试集一起看，测试集准确率93.88%，NG漏检不增加且OK过杀更少",
    model_file_name="推理模型_综合最优_当前划分.joblib",
    ng_weight=2.0,
    threshold=0.5,
)

CONFIGS = {
    BALANCED_BEST_SCRIPT: BALANCED_BEST_CONFIG,
    NG_ZERO_MISS_SCRIPT: common.ZERO_NG_CONFIG,
}


def build_artifact(config):
    with contextlib.redirect_stdout(sys.stderr):
        return common.build_model_artifact(
            config=config,
            feature_csv=common.FEATURE_CSV,
            source_model_file=common.SOURCE_MODEL_FILE,
            model_file=common.RESULT_DIR / config.model_file_name,
            force=False,
        )


ARTIFACTS = {script: build_artifact(config) for script, config in CONFIGS.items()}
print(json.dumps({"ready": True, "scripts": list(CONFIGS)}, ensure_ascii=False), flush=True)


def infer(request: dict) -> dict:
    script = request.get("script") or BALANCED_BEST_SCRIPT
    if script not in ARTIFACTS:
        raise ValueError(f"Unknown inference script: {script}")

    forward_tdms = Path(request["forward_tdms"])
    reverse_tdms = Path(request["reverse_tdms"])
    default_sample_rate = request.get("default_sample_rate")
    if default_sample_rate is not None:
        default_sample_rate = float(default_sample_rate)

    with contextlib.redirect_stdout(sys.stderr):
        result = common.infer_pair(
            forward_tdms=forward_tdms,
            reverse_tdms=reverse_tdms,
            artifact=ARTIFACTS[script],
            default_sample_rate=default_sample_rate,
        )

    return {
        "ok": True,
        "script": script,
        "result": result["推理结果"],
        "score": result["SVM分数"],
        "threshold": result["判定阈值"],
        "standard": result["标准"],
        "forward_points": result["正转TDMS信息"]["点数"],
        "reverse_points": result["反转TDMS信息"]["点数"],
        "forward_sample_rate": result["正转TDMS信息"]["采样率"],
        "reverse_sample_rate": result["反转TDMS信息"]["采样率"],
    }


def main() -> int:
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue

        try:
            request = json.loads(line)
            if request.get("command") == "quit":
                print(json.dumps({"ok": True, "bye": True}, ensure_ascii=False), flush=True)
                return 0

            response = infer(request)
        except Exception as exc:
            response = {"ok": False, "error": str(exc)}

        print(json.dumps(response, ensure_ascii=False), flush=True)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
