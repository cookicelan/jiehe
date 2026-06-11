# -*- coding: utf-8 -*-
from __future__ import annotations

import argparse
import csv
import json
import sys
from pathlib import Path
from typing import Any

import joblib
import pandas as pd

from audio_indicator_functions import extract_all_indicators
from deps.tdms_to_wav import read_tdms_ch1


MODEL_PATH = Path(__file__).resolve().parent / "models" / "tdms_ch1_pair_svm_model.joblib"
SIX_THRESHOLDS = [-1.0, -0.5, 0.15, 0.87, 1.5]


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Infer OK/NG from a pair of TDMS files, ch1 only.")
    parser.add_argument("tdms_a", type=Path, help="One TDMS file, preferably 正转 or 反转.")
    parser.add_argument("tdms_b", type=Path, help="The other TDMS file.")
    parser.add_argument("--model", type=Path, default=MODEL_PATH, help="Joblib model path.")
    parser.add_argument("--output-csv", type=Path, default=None, help="Save inference result to CSV.")
    parser.add_argument("--default-sample-rate", type=float, default=None, help="Fallback sample rate if TDMS metadata is missing.")
    return parser.parse_args()


def identify_pair(a: Path, b: Path) -> tuple[Path, Path]:
    a_name = a.name
    b_name = b.name
    a_forward = "正转" in a_name
    a_reverse = "反转" in a_name
    b_forward = "正转" in b_name
    b_reverse = "反转" in b_name
    if a_forward and b_reverse:
        return a, b
    if a_reverse and b_forward:
        return b, a
    if a_forward and not b_forward:
        return a, b
    if b_forward and not a_forward:
        return b, a
    if a_reverse and not b_reverse:
        return b, a
    if b_reverse and not a_reverse:
        return a, b
    return a, b


def six_band(score: float) -> tuple[str, str]:
    if score <= -1.0:
        return "1_高置信OK", "OK"
    if score <= -0.5:
        return "2_倾向OK", "OK"
    if score <= 0.15:
        return "3_弱倾向OK", "OK"
    if score <= 0.87:
        return "4_弱倾向NG", "NG"
    if score <= 1.5:
        return "5_倾向NG", "NG"
    return "6_高置信NG", "NG"


def extract_prefixed_features(path: Path, prefix: str, default_sample_rate: float | None) -> tuple[dict[str, float], dict[str, Any]]:
    result = read_tdms_ch1(path, default_sample_rate=default_sample_rate)
    indicators = extract_all_indicators(result.data, int(round(result.sample_rate)))
    features = {f"{prefix}_{k}": float(v) for k, v in indicators.items()}
    info = {
        f"{prefix}_TDMS路径": str(path.resolve()),
        f"{prefix}_ch1通道名": result.channel_name,
        f"{prefix}_采样率": result.sample_rate,
        f"{prefix}_点数": result.point_count,
        f"{prefix}_通道数": result.channel_count,
        f"{prefix}_读取警告": ";".join(result.warnings),
    }
    return features, info


def run_inference(tdms_a: Path, tdms_b: Path, model_path: Path, default_sample_rate: float | None) -> dict[str, Any]:
    forward_path, reverse_path = identify_pair(tdms_a, tdms_b)
    bundle = joblib.load(model_path)
    pipeline = bundle["pipeline"]
    selected_features = list(bundle["selected_features"])
    best_params = bundle.get("best_params", {})
    binary_threshold = float(best_params.get("svm_threshold", 0.0))
    thresholds = list(bundle.get("six_band_thresholds", SIX_THRESHOLDS))

    forward_features, forward_info = extract_prefixed_features(forward_path, "正转", default_sample_rate)
    reverse_features, reverse_info = extract_prefixed_features(reverse_path, "反转", default_sample_rate)
    row = {**forward_features, **reverse_features}
    X = pd.DataFrame([{name: row.get(name) for name in selected_features}])
    score = float(pipeline.decision_function(X)[0])
    binary_label = "NG" if score > binary_threshold else "OK"
    band, target_label = six_band(score)
    result = {
        "SVM分数": score,
        "二分类阈值": binary_threshold,
        "二分类预测标签": binary_label,
        "六段分类结果": band,
        "目标标签": target_label,
        "使用的5个阈值": json.dumps(thresholds, ensure_ascii=False),
        **forward_info,
        **reverse_info,
        "模型路径": str(model_path.resolve()),
        "使用特征数": len(selected_features),
    }
    return result


def write_csv(path: Path, row: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(row.keys()))
        writer.writeheader()
        writer.writerow(row)


def main() -> int:
    args = parse_args()
    result = run_inference(args.tdms_a, args.tdms_b, args.model, args.default_sample_rate)
    print(json.dumps(result, ensure_ascii=False, indent=2))
    if args.output_csv:
        write_csv(args.output_csv, result)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
