#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""输入一个电机样本的正转/反转 TDMS，输出 ch1 SVM 六段分类。

六段分类使用 5 个固定阈值：
    score <= -1.0          -> 1_高置信OK
    -1.0 < score <= -0.5   -> 2_倾向OK
    -0.5 < score <= 0.15   -> 3_弱倾向OK
    0.15 < score <= 0.87   -> 4_弱倾向NG
    0.87 < score <= 1.5    -> 5_倾向NG
    score > 1.5            -> 6_高置信NG

注意：SVM 分数越大越像 NG，越小越像 OK。
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import re
import sys
from pathlib import Path
from typing import Any


PACKAGE_DIR = Path(__file__).resolve().parent
VENDOR_DIR = PACKAGE_DIR / "vendor"
DEPS_DIR = PACKAGE_DIR / "deps"
MODEL_FILE = PACKAGE_DIR / "models" / "all_motors_ch1_pair_feature_svm_weight_threshold_model.joblib"

# 如果把第三方库安装/复制到了 vendor 目录，优先从 vendor 目录导入。
if VENDOR_DIR.exists() and sys.version_info[:2] == (3, 12):
    sys.path.insert(0, str(VENDOR_DIR))
sys.path.insert(0, str(PACKAGE_DIR))
sys.path.insert(0, str(DEPS_DIR))

import joblib
import numpy as np


CH1_RE = re.compile(r"ch0*1(?!\d)", re.IGNORECASE)

THRESHOLD_HIGH_OK = -1.0
THRESHOLD_MID_OK = -0.5
THRESHOLD_WEAK_SPLIT = 0.15
THRESHOLD_MID_NG = 0.87
THRESHOLD_HIGH_NG = 1.5


def load_module(module_name: str, path: Path):
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"无法导入依赖文件: {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def is_ch1_name(text: str) -> bool:
    return bool(CH1_RE.search(text))


def load_runtime_dependencies():
    tdms_base = load_module("tdms_to_wav_runtime", DEPS_DIR / "tdms_to_wav.py")
    audio_ind = load_module("audio_indicator_functions_runtime", PACKAGE_DIR / "audio_indicator_functions.py")
    return tdms_base, audio_ind


def read_tdms_ch1(source: Path, default_sample_rate: float | None = None):
    """只读取 TDMS 的 ch1，返回信号、采样率、group、channel。

    ch1 判断规则和训练时一致：优先看通道名里是否包含 ch1；如果通道名没有，
    再把 group/channel/文件名拼起来查找 ch1。
    """

    tdms_base, _ = load_runtime_dependencies()
    candidates: list[tuple[str, str, object]] = []
    with tdms_base.open_tdms_compatible(source) as tdms:
        for group in tdms.groups():
            for channel in group.channels():
                combined = f"{group.name}/{channel.name}/{source.name}"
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
            raise ValueError("ch1 通道缺少采样率属性，请加 --default-sample-rate，例如 51200")

        sample_rate = tdms_base.wav_sample_rate(rate, source, group_name, channel_name)
        arrays = tdms_base.channel_arrays(channel, raw=False)
        if not arrays:
            raise ValueError("ch1 通道没有数据")
        _, data = arrays[0]
        values = np.asarray(data, dtype=np.float64).reshape(-1)
        if values.size == 0:
            raise ValueError("ch1 通道为空")
        return np.nan_to_num(values, copy=False), sample_rate, group_name, channel_name


def extract_features(tdms_path: Path, default_sample_rate: float | None):
    _, audio_ind = load_runtime_dependencies()
    values, sample_rate, group_name, channel_name = read_tdms_ch1(tdms_path.resolve(), default_sample_rate)
    features = audio_ind.extract_all_indicators(values, sample_rate)
    info = {
        "TDMS路径": str(tdms_path.resolve()),
        "TDMS文件名": tdms_path.name,
        "group": group_name,
        "channel": channel_name,
        "采样率": sample_rate,
        "点数": int(values.size),
        "时长秒": float(values.size / sample_rate),
    }
    return features, info


def filename_direction(path: Path) -> str | None:
    name = path.name
    if "正转" in name or "正传" in name:
        return "正转"
    if "反转" in name:
        return "反转"
    return None


def resolve_pair(first: Path, second: Path, auto_direction: bool) -> tuple[Path, Path, str]:
    """确定哪个文件作为正转，哪个文件作为反转。

    默认会根据文件名里的“正转/反转”自动纠正顺序；如果文件名没有方向信息，
    就按命令行顺序：第一个正转，第二个反转。
    """

    if not auto_direction:
        return first, second, "按输入顺序：第1个正转，第2个反转"

    d1 = filename_direction(first)
    d2 = filename_direction(second)
    if d1 == "正转" and d2 == "反转":
        return first, second, "已按文件名确认：第1个正转，第2个反转"
    if d1 == "反转" and d2 == "正转":
        return second, first, "已按文件名自动调整：第2个正转，第1个反转"
    return first, second, "文件名方向不完整或不唯一，按输入顺序：第1个正转，第2个反转"


def build_model_row(forward_tdms: Path, reverse_tdms: Path, base_features: list[str], default_sample_rate: float | None):
    forward_features, forward_info = extract_features(forward_tdms, default_sample_rate)
    reverse_features, reverse_info = extract_features(reverse_tdms, default_sample_rate)

    missing = [f for f in base_features if f not in forward_features or f not in reverse_features]
    if missing:
        raise RuntimeError(f"缺少 {len(missing)} 个训练特征，前几个: {', '.join(missing[:10])}")

    values: list[float] = []
    for feature in base_features:
        values.append(float(forward_features[feature]))
        values.append(float(reverse_features[feature]))
    return np.array([values], dtype=np.float64), forward_info, reverse_info


def six_band_from_score(score: float) -> tuple[str, str, str]:
    if score <= THRESHOLD_HIGH_OK:
        return "1_高置信OK", "OK", "最稳的OK段；当前验证中该段没有NG混入"
    if score <= THRESHOLD_MID_OK:
        return "2_倾向OK", "OK", "偏OK，但比高置信OK弱"
    if score <= THRESHOLD_WEAK_SPLIT:
        return "3_弱倾向OK", "OK", "弱偏OK，接近中间区域"
    if score <= THRESHOLD_MID_NG:
        return "4_弱倾向NG", "NG", "弱偏NG，接近中间区域"
    if score <= THRESHOLD_HIGH_NG:
        return "5_倾向NG", "NG", "偏NG，但比高置信NG弱"
    return "6_高置信NG", "NG", "最稳的NG段；当前验证中该段没有OK混入"


def infer(forward_tdms: Path, reverse_tdms: Path, model_file: Path, default_sample_rate: float | None):
    payload = joblib.load(model_file)
    model = payload["model"]
    base_features = list(payload["base_features"])
    selected_columns = list(payload["selected_columns"])
    selected_base_features = list(payload.get("selected_base_features", []))

    X, forward_info, reverse_info = build_model_row(forward_tdms, reverse_tdms, base_features, default_sample_rate)
    score = float(model.decision_function(X[:, selected_columns])[0])
    band, target, note = six_band_from_score(score)
    return {
        "六段分类": band,
        "目标标签": target,
        "SVM分数": score,
        "说明": note,
        "正转TDMS信息": forward_info,
        "反转TDMS信息": reverse_info,
        "模型文件": str(model_file.resolve()),
        "模型核函数": payload.get("best_row", {}).get("SVM核函数", payload.get("model_params", {}).get("kernel", "")),
        "C": payload.get("best_row", {}).get("C", payload.get("model_params", {}).get("C", "")),
        "gamma": payload.get("best_row", {}).get("gamma", payload.get("model_params", {}).get("gamma", "")),
        "OK权重": payload.get("best_row", {}).get("OK权重", payload.get("model_params", {}).get("OK_weight", "")),
        "NG权重": payload.get("best_row", {}).get("NG权重", payload.get("model_params", {}).get("NG_weight", "")),
        "选中基础特征数": len(selected_base_features),
        "模型输入特征数": len(selected_columns),
    }


def result_row(result: dict[str, Any]) -> dict[str, Any]:
    fwd = result["正转TDMS信息"]
    rev = result["反转TDMS信息"]
    return {
        "六段分类": result["六段分类"],
        "目标标签": result["目标标签"],
        "SVM分数": result["SVM分数"],
        "说明": result["说明"],
        "阈值1_高置信OK上限": THRESHOLD_HIGH_OK,
        "阈值2_倾向OK上限": THRESHOLD_MID_OK,
        "阈值3_OKNG弱倾向分界": THRESHOLD_WEAK_SPLIT,
        "阈值4_倾向NG上限": THRESHOLD_MID_NG,
        "阈值5_高置信NG下限": THRESHOLD_HIGH_NG,
        "正转TDMS": fwd["TDMS路径"],
        "反转TDMS": rev["TDMS路径"],
        "正转channel": fwd["channel"],
        "反转channel": rev["channel"],
        "正转采样率": fwd["采样率"],
        "反转采样率": rev["采样率"],
        "正转点数": fwd["点数"],
        "反转点数": rev["点数"],
        "模型文件": result["模型文件"],
        "模型核函数": result["模型核函数"],
        "C": result["C"],
        "gamma": result["gamma"],
        "OK权重": result["OK权重"],
        "NG权重": result["NG权重"],
        "选中基础特征数": result["选中基础特征数"],
        "模型输入特征数": result["模型输入特征数"],
    }


def write_csv(path: Path, row: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(row))
        writer.writeheader()
        writer.writerow(row)


def print_result(result: dict[str, Any], direction_message: str) -> None:
    fwd = result["正转TDMS信息"]
    rev = result["反转TDMS信息"]
    print(direction_message)
    print(f"六段分类: {result['六段分类']}")
    print(f"目标标签: {result['目标标签']}")
    print(f"SVM分数: {result['SVM分数']:.12g}")
    print(f"说明: {result['说明']}")
    print("阈值: <=-1.0 高置信OK；<=-0.5 倾向OK；<=0.15 弱倾向OK；<=0.87 弱倾向NG；<=1.5 倾向NG；>1.5 高置信NG")
    print(f"正转ch1: {fwd['channel']}, 采样率={fwd['采样率']}, 点数={fwd['点数']}")
    print(f"反转ch1: {rev['channel']}, 采样率={rev['采样率']}, 点数={rev['点数']}")
    print(f"模型: {result['模型文件']}")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="TDMS ch1 正反转 SVM 六段阈值推理")
    parser.add_argument("tdms1", type=Path, help="第1个 TDMS；默认按文件名识别正/反转，识别不到时当作正转")
    parser.add_argument("tdms2", type=Path, help="第2个 TDMS；默认按文件名识别正/反转，识别不到时当作反转")
    parser.add_argument("--model-file", type=Path, default=MODEL_FILE, help="模型 joblib 文件")
    parser.add_argument("--default-sample-rate", type=float, default=None, help="TDMS 没有采样率属性时手动指定，例如 51200")
    parser.add_argument("--no-auto-direction", action="store_true", help="关闭文件名正反转自动识别，强制第1个正转、第2个反转")
    parser.add_argument("--output-csv", type=Path, default=None, help="可选：保存本次推理结果 CSV")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    forward_tdms, reverse_tdms, direction_message = resolve_pair(
        args.tdms1.resolve(),
        args.tdms2.resolve(),
        auto_direction=not args.no_auto_direction,
    )
    result = infer(forward_tdms, reverse_tdms, args.model_file.resolve(), args.default_sample_rate)
    print_result(result, direction_message)
    if args.output_csv is not None:
        row = result_row(result)
        write_csv(args.output_csv.resolve(), row)
        print(f"结果CSV: {args.output_csv.resolve()}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
