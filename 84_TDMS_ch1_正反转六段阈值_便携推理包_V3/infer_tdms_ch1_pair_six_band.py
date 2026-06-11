#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""TDMS ch1 正反转成对推理脚本。

输入两个 TDMS 文件，脚本会：
1. 自动识别正转/反转顺序，识别不到时按输入顺序：第一个正转、第二个反转。
2. 只读取 ch1 通道。
3. 使用 audio_indicator_functions.py 提取与训练一致的 audio indicator 特征。
4. 加载 models/tdms_ch1_pair_six_band_svm.joblib。
5. 输出 SVM 分数、二分类标签、六段分类结果和 5 个六段阈值。
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import json
import re
import sys
from pathlib import Path
from typing import Any

import joblib
import numpy as np


PACKAGE_DIR = Path(__file__).resolve().parent
DEPS_DIR = PACKAGE_DIR / "deps"
DEFAULT_MODEL = PACKAGE_DIR / "models" / "tdms_ch1_pair_six_band_svm.joblib"
CH1_RE = re.compile(r"ch0*1(?!\d)", re.IGNORECASE)


def configure_stdout() -> None:
    """让 Windows 控制台尽量正常显示中文；不支持时静默跳过。"""
    try:
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stderr.reconfigure(encoding="utf-8")
    except Exception:
        pass


def load_module(module_name: str, path: Path):
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"无法导入依赖脚本: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


tdms_base = load_module("tdms_to_wav_local", DEPS_DIR / "tdms_to_wav.py")
audio_ind = load_module("audio_indicator_functions_local", PACKAGE_DIR / "audio_indicator_functions.py")


def is_ch1_name(text: str) -> bool:
    return bool(CH1_RE.search(text))


def read_tdms_ch1(path: Path, default_sample_rate: float | None = None) -> tuple[np.ndarray, int, str, str]:
    """只读取 TDMS 的 ch1 通道，返回数据、采样率、group 名、channel 名。"""
    candidates: list[tuple[str, str, object]] = []
    with tdms_base.open_tdms_compatible(path) as tdms:
        for group in tdms.groups():
            for channel in group.channels():
                combined = f"{group.name}/{channel.name}/{path.name}"
                if is_ch1_name(channel.name) or is_ch1_name(combined):
                    candidates.append((group.name, channel.name, channel))

        if not candidates:
            all_channels = [f"{group.name}/{channel.name}" for group in tdms.groups() for channel in group.channels()]
            raise ValueError(f"未找到 ch1 通道；可用通道前20个: {'; '.join(all_channels[:20])}")

        group_name, channel_name, channel = candidates[0]
        rate = tdms_base.sample_rate_from_properties(channel.properties)
        if rate is None:
            rate = default_sample_rate
        if rate is None:
            raise ValueError("ch1 通道缺少采样率属性，请使用 --default-sample-rate 指定，例如 51200")

        sample_rate = int(tdms_base.wav_sample_rate(rate, path, group_name, channel_name))
        arrays = tdms_base.channel_arrays(channel, raw=False)
        if not arrays:
            raise ValueError("ch1 通道没有数据")

        _, data = arrays[0]
        values = np.asarray(data, dtype=np.float64).reshape(-1)
        if values.size == 0:
            raise ValueError("ch1 通道为空")
        return np.nan_to_num(values, copy=False), sample_rate, group_name, channel_name


def direction_from_name(path: Path) -> str | None:
    name = path.name
    if "正转" in name or "正传" in name:
        return "正转"
    if "反转" in name:
        return "反转"
    return None


def resolve_forward_reverse(tdms1: Path, tdms2: Path, auto_direction: bool = True) -> tuple[Path, Path, str]:
    if not auto_direction:
        return tdms1, tdms2, "未启用自动识别，按输入顺序：第一个正转，第二个反转"

    d1 = direction_from_name(tdms1)
    d2 = direction_from_name(tdms2)
    if d1 == "正转" and d2 == "反转":
        return tdms1, tdms2, "已按文件名识别：第一个正转，第二个反转"
    if d1 == "反转" and d2 == "正转":
        return tdms2, tdms1, "已按文件名自动调整：第二个正转，第一个反转"
    return tdms1, tdms2, "文件名方向识别不完整，按输入顺序：第一个正转，第二个反转"


def six_band_from_score(score: float, thresholds: list[float]) -> tuple[str, str]:
    t1, t2, t3, t4, t5 = thresholds
    if score <= t1:
        return "1_高置信OK", "OK"
    if score <= t2:
        return "2_一般的OK", "OK"
    if score <= t3:
        return "3_弱倾向OK", "OK"
    if score <= t4:
        return "4_弱倾向NG", "NG"
    if score <= t5:
        return "5_一般的NG", "NG"
    return "6_高置信NG", "NG"


def extract_one_tdms(path: Path, default_sample_rate: float | None) -> tuple[dict[str, float], dict[str, Any]]:
    values, sample_rate, group_name, channel_name = read_tdms_ch1(path.resolve(), default_sample_rate)
    features = audio_ind.extract_all_indicators(values, sample_rate)
    info = {
        "TDMS路径": str(path.resolve()),
        "group": group_name,
        "ch1通道名": channel_name,
        "采样率": sample_rate,
        "点数": int(values.size),
        "时长秒": float(values.size / sample_rate),
    }
    return {key: float(value) for key, value in features.items()}, info


def build_model_input(
    forward_tdms: Path,
    reverse_tdms: Path,
    base_features: list[str],
    default_sample_rate: float | None,
) -> tuple[np.ndarray, list[dict[str, Any]], dict[str, Any], dict[str, Any]]:
    forward_features, forward_info = extract_one_tdms(forward_tdms, default_sample_rate)
    reverse_features, reverse_info = extract_one_tdms(reverse_tdms, default_sample_rate)

    values: list[float] = []
    selected_feature_rows: list[dict[str, Any]] = []
    for index, feature in enumerate(base_features, start=1):
        if feature not in forward_features or feature not in reverse_features:
            raise RuntimeError(f"缺少训练所需特征: {feature}")
        forward_value = float(forward_features[feature])
        reverse_value = float(reverse_features[feature])
        values.extend([forward_value, reverse_value])
        selected_feature_rows.append(
            {
                "序号": index,
                "基础指标": feature,
                "正转特征名": f"正转_{feature}",
                "反转特征名": f"反转_{feature}",
                "正转特征值": forward_value,
                "反转特征值": reverse_value,
            }
        )

    return np.asarray([values], dtype=np.float64), selected_feature_rows, forward_info, reverse_info


def infer_pair(tdms1: Path, tdms2: Path, model_path: Path, default_sample_rate: float | None, auto_direction: bool) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    forward_tdms, reverse_tdms, direction_message = resolve_forward_reverse(tdms1, tdms2, auto_direction)
    payload = joblib.load(model_path)

    model = payload["model"]
    base_features = list(payload["base_features"])
    selected_columns = list(payload["selected_columns"])
    selected_base_features = list(payload.get("selected_base_features", []))
    binary_threshold = float(payload.get("binary_threshold", 0.0))
    six_thresholds = [float(value) for value in payload["six_band_thresholds"]]

    X_all, feature_rows_all, forward_info, reverse_info = build_model_input(
        forward_tdms=forward_tdms,
        reverse_tdms=reverse_tdms,
        base_features=base_features,
        default_sample_rate=default_sample_rate,
    )

    score = float(model.decision_function(X_all[:, selected_columns])[0])
    binary_label = "NG" if score > binary_threshold else "OK"
    six_band, six_target_label = six_band_from_score(score, six_thresholds)

    selected_set = set(selected_base_features)
    feature_rows = [row for row in feature_rows_all if row["基础指标"] in selected_set]

    result = {
        "方向识别": direction_message,
        "SVM分数": score,
        "二分类阈值": binary_threshold,
        "二分类标签": binary_label,
        "六段分类结果": six_band,
        "六段目标标签": six_target_label,
        "六段阈值1": six_thresholds[0],
        "六段阈值2": six_thresholds[1],
        "六段阈值3": six_thresholds[2],
        "六段阈值4": six_thresholds[3],
        "六段阈值5": six_thresholds[4],
        "正转TDMS路径": forward_info["TDMS路径"],
        "反转TDMS路径": reverse_info["TDMS路径"],
        "正转group": forward_info["group"],
        "反转group": reverse_info["group"],
        "正转ch1通道名": forward_info["ch1通道名"],
        "反转ch1通道名": reverse_info["ch1通道名"],
        "正转采样率": forward_info["采样率"],
        "反转采样率": reverse_info["采样率"],
        "正转点数": forward_info["点数"],
        "反转点数": reverse_info["点数"],
        "正转时长秒": forward_info["时长秒"],
        "反转时长秒": reverse_info["时长秒"],
        "模型文件": str(model_path.resolve()),
        "模型基础特征数": len(base_features),
        "最终入模基础特征数": len(selected_base_features),
        "最终入模SVM输入维度": len(selected_columns),
    }
    return result, feature_rows


def write_one_row_csv(path: Path, row: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(row))
        writer.writeheader()
        writer.writerow(row)


def write_rows_csv(path: Path, rows: list[dict[str, Any]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        path.write_text("", encoding="utf-8-sig")
        return
    fieldnames: list[str] = []
    for row in rows:
        for key in row:
            if key not in fieldnames:
                fieldnames.append(key)
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=fieldnames, extrasaction="ignore")
        writer.writeheader()
        writer.writerows(rows)


def print_result(result: dict[str, Any]) -> None:
    print(f"方向识别: {result['方向识别']}")
    print(f"SVM分数: {result['SVM分数']:.12g}")
    print(f"二分类标签: {result['二分类标签']}  (阈值: {result['二分类阈值']})")
    print(f"六段分类结果: {result['六段分类结果']}")
    print(f"六段目标标签: {result['六段目标标签']}")
    print(
        "六段阈值: "
        f"{result['六段阈值1']}, {result['六段阈值2']}, {result['六段阈值3']}, "
        f"{result['六段阈值4']}, {result['六段阈值5']}"
    )
    print(f"正转ch1: {result['正转ch1通道名']} | 采样率={result['正转采样率']} | 点数={result['正转点数']}")
    print(f"反转ch1: {result['反转ch1通道名']} | 采样率={result['反转采样率']} | 点数={result['反转点数']}")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="TDMS ch1 正反转成对 SVM 六段分类推理")
    parser.add_argument("tdms1", type=Path, help="第一个 TDMS；默认自动识别正转/反转")
    parser.add_argument("tdms2", type=Path, help="第二个 TDMS；识别不到时按输入顺序当作反转")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL, help="joblib 模型路径")
    parser.add_argument("--output-csv", type=Path, default=None, help="保存推理结果 CSV")
    parser.add_argument("--output-json", type=Path, default=None, help="保存推理结果 JSON")
    parser.add_argument("--output-feature-csv", type=Path, default=None, help="保存最终入模 24 个基础特征的正反转特征值")
    parser.add_argument("--default-sample-rate", type=float, default=None, help="TDMS 缺少采样率属性时手动指定，例如 51200")
    parser.add_argument("--no-auto-direction", action="store_true", help="不按文件名自动识别方向，强制第一个正转、第二个反转")
    return parser.parse_args()


def main() -> int:
    configure_stdout()
    args = parse_args()
    result, feature_rows = infer_pair(
        tdms1=args.tdms1,
        tdms2=args.tdms2,
        model_path=args.model.resolve(),
        default_sample_rate=args.default_sample_rate,
        auto_direction=not args.no_auto_direction,
    )
    print_result(result)

    if args.output_csv:
        write_one_row_csv(args.output_csv, result)
        print(f"已保存推理结果CSV: {args.output_csv}")
    if args.output_json:
        args.output_json.parent.mkdir(parents=True, exist_ok=True)
        args.output_json.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"已保存推理结果JSON: {args.output_json}")
    if args.output_feature_csv:
        write_rows_csv(args.output_feature_csv, feature_rows)
        print(f"已保存入模特征值CSV: {args.output_feature_csv}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
