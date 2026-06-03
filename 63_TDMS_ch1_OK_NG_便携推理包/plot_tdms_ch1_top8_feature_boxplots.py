#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""把一个电机样本的 top8 特征叠加到训练集 OK/NG 箱线图上。

用途：
    输入一个电机样本的两个 TDMS 文件，一个正转、一个反转；
    只读取每个 TDMS 的 ch1；
    提取和前面 SVM 训练一致的 audio_indicator 全部特征；
    从训练集区分度排序表里取 OK/NG 区分度最好的 8 个基础特征；
    画 4行2列 共 8 张箱线图；
    每张子图显示训练集 OK/NG 的正转/反转分布；
    同时把当前输入样本的正转/反转特征值画成大圆点。

为什么用训练集：
    这个图的目标是看“新样本落在训练分布的什么位置”。
    因此底图只使用当前划分里的训练集样本，避免把测试集也混到底图里。

为什么不重新算训练集特征：
    训练集特征已经保存在 data/电机单位_正反转_audio_indicator原始特征明细.csv。
    每次运行都重新读取所有 TDMS 会很慢，所以这里直接读取缓存好的训练特征；
    只对当前输入的两个 TDMS 重新读取 ch1 并计算特征。

输入约定：
    两个 TDMS 文件名里必须能识别“正转”和“反转”；
    两个参数顺序可以随便传，脚本会根据文件名自动判断方向；
    如果文件名没有“正转/反转”，脚本会报错，避免方向弄反。

输出：
    1. PNG箱线图；
    2. 当前输入样本 top8 特征值 CSV；
    3. 实际使用的 top8 特征列表 CSV。
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import math
import re
import sys
from pathlib import Path
from typing import Any

import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np


SCRIPT_DIR = Path(__file__).resolve().parent
PACKAGE_ROOT = SCRIPT_DIR
DATA_DIR = PACKAGE_ROOT / "data"
DEPS_DIR = PACKAGE_ROOT / "deps"
DEFAULT_FEATURE_CSV = DATA_DIR / "电机单位_正反转_audio_indicator原始特征明细.csv"
DEFAULT_RANK_CSV = DATA_DIR / "训练集_基础指标区分度排序.csv"
DEFAULT_SPLIT_CSV = DATA_DIR / "当前划分_训练测试划分.csv"
DEFAULT_OUTPUT_DIR = PACKAGE_ROOT / "outputs"

DIRECTIONS = ("正转", "反转")
LABELS = ("OK", "NG")


def configure_fonts() -> None:
    """配置中文字体，避免图里的中文标题和坐标轴乱码。"""

    plt.rcParams["font.sans-serif"] = [
        "Microsoft YaHei",
        "SimHei",
        "Noto Sans CJK SC",
        "Arial Unicode MS",
        "DejaVu Sans",
    ]
    plt.rcParams["axes.unicode_minus"] = False


def load_module(module_name: str, path: Path):
    """按文件路径动态导入本地依赖脚本。"""

    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Cannot import {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def load_dependencies() -> tuple[Any, Any]:
    """加载 TDMS ch1 读取函数和 audio_indicator 特征函数。"""

    sys.path.insert(0, str(DEPS_DIR))
    sys.path.insert(0, str(PACKAGE_ROOT))
    tdms_reader = load_module("tdms_ch1_reader_for_boxplot", DEPS_DIR / "train_所有电机_tdms_ch1_ok_ng_svm.py")
    audio_ind = load_module("audio_indicator_functions_for_boxplot", PACKAGE_ROOT / "audio_indicator_functions.py")
    return tdms_reader, audio_ind


def read_csv_rows(path: Path) -> list[dict[str, str]]:
    """读取 UTF-8-SIG CSV，返回字典列表。"""

    with path.open("r", encoding="utf-8-sig", newline="") as fh:
        return list(csv.DictReader(fh))


def write_csv(path: Path, rows: list[dict[str, Any]]) -> None:
    """写 CSV，字段顺序按第一行的 key 保存。"""

    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        path.write_text("", encoding="utf-8-sig")
        return
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def to_float(value: str | float | int | None) -> float:
    """把 CSV 里的字符串安全转成 float，失败时返回 NaN。"""

    try:
        out = float(value)  # type: ignore[arg-type]
    except (TypeError, ValueError):
        return math.nan
    return out if math.isfinite(out) else math.nan


def detect_direction(path: Path) -> str:
    """从文件名判断正转/反转。"""

    name = path.name
    if "正转" in name:
        return "正转"
    if "反转" in name:
        return "反转"
    raise ValueError(f"文件名里没有找到“正转”或“反转”: {path}")


def normalize_sample_name(path_a: Path, path_b: Path) -> str:
    """尽量从两个文件名里提取样本名，用于输出文件命名。"""

    joined = f"{path_a.stem}_{path_b.stem}"
    match = re.search(r"(OK|NG)[A-Z]*\d+", joined, flags=re.IGNORECASE)
    if match:
        return match.group(0).upper()
    return re.sub(r"[^\w\u4e00-\u9fff-]+", "_", path_a.stem[:40])


def resolve_tdms_pair(tdms_a: Path, tdms_b: Path) -> dict[str, Path]:
    """根据文件名自动把两个 TDMS 分成正转和反转。"""

    items = [(detect_direction(tdms_a), tdms_a), (detect_direction(tdms_b), tdms_b)]
    by_direction: dict[str, Path] = {}
    for direction, path in items:
        if direction in by_direction:
            raise ValueError(f"输入里出现了两个{direction}文件，缺少另一方向: {tdms_a}, {tdms_b}")
        by_direction[direction] = path
    missing = [direction for direction in DIRECTIONS if direction not in by_direction]
    if missing:
        raise ValueError(f"缺少方向: {', '.join(missing)}")
    return by_direction


def load_training_rows(feature_csv: Path, split_csv: Path) -> list[dict[str, str]]:
    """读取训练集样本的缓存特征。

    feature_csv 是所有电机样本的正反转特征；
    split_csv 记录当前划分里每个样本属于训练集还是测试集。
    """

    split_rows = read_csv_rows(split_csv)
    train_samples = {row["样本名"] for row in split_rows if row.get("数据集") == "训练集"}
    all_rows = read_csv_rows(feature_csv)
    train_rows = [row for row in all_rows if row.get("样本名") in train_samples]
    if not train_rows:
        raise RuntimeError("没有从特征CSV和划分CSV中匹配到训练集样本。")
    return train_rows


def load_top_features(rank_csv: Path, feature_rows: list[dict[str, str]], top_n: int) -> list[dict[str, Any]]:
    """从训练集区分度排序表里取前 top_n 个可用基础特征。"""

    rank_rows = read_csv_rows(rank_csv)
    available_columns = set(feature_rows[0])
    selected: list[dict[str, Any]] = []
    for row in rank_rows:
        feature = row["基础指标"]
        if f"正转_{feature}" not in available_columns or f"反转_{feature}" not in available_columns:
            continue
        selected.append(
            {
                "基础指标": feature,
                "中文描述": row.get("中文描述", feature),
                "指标类型": row.get("指标类型", ""),
                "正转AUC": to_float(row.get("正转AUC")),
                "反转AUC": to_float(row.get("反转AUC")),
                "成对平均AUC": to_float(row.get("成对平均AUC")),
                "成对稳健效应量": to_float(row.get("成对稳健效应量")),
            }
        )
        if len(selected) >= top_n:
            break
    if len(selected) < top_n:
        raise RuntimeError(f"可用top特征只有 {len(selected)} 个，少于需要的 {top_n} 个。")
    return selected


def training_values(feature_rows: list[dict[str, str]], label: str, direction: str, feature: str) -> np.ndarray:
    """取训练集中某个标签、某个方向、某个特征的所有有限值。"""

    column = f"{direction}_{feature}"
    values = [
        to_float(row.get(column))
        for row in feature_rows
        if row.get("真实标签") == label
    ]
    arr = np.array(values, dtype=np.float64)
    return arr[np.isfinite(arr)]


def extract_input_features(tdms_by_direction: dict[str, Path], default_sample_rate: float | None) -> dict[str, dict[str, float]]:
    """读取输入样本的正转/反转 TDMS ch1，并计算全部 audio_indicator 特征。"""

    tdms_reader, audio_ind = load_dependencies()
    out: dict[str, dict[str, float]] = {}
    for direction in DIRECTIONS:
        path = tdms_by_direction[direction]
        values, sample_rate, group_name, channel_name = tdms_reader.read_tdms_ch1(path.resolve(), default_sample_rate)
        features = audio_ind.extract_all_indicators(values, sample_rate)
        out[direction] = {key: float(value) for key, value in features.items()}
        print(
            f"{direction}: {path.name}, channel={channel_name}, "
            f"sample_rate={sample_rate}, points={values.size}, duration={values.size / sample_rate:.3f}s"
        )
    return out


def should_use_log_scale(values: list[np.ndarray], sample_values: list[float]) -> bool:
    """当全部值为正且跨度很大时，用log坐标让箱线图更容易看。"""

    merged = []
    for arr in values:
        merged.extend(arr[np.isfinite(arr)].tolist())
    merged.extend([value for value in sample_values if math.isfinite(value)])
    if not merged:
        return False
    arr = np.array(merged, dtype=np.float64)
    arr = arr[np.isfinite(arr)]
    if arr.size == 0 or np.any(arr <= 0):
        return False
    return float(np.max(arr) / max(np.min(arr), 1e-300)) > 50.0


def plot_feature_boxplots(
    feature_rows: list[dict[str, str]],
    top_features: list[dict[str, Any]],
    input_features: dict[str, dict[str, float]],
    sample_name: str,
    output_png: Path,
    show_training_points: bool = True,
) -> None:
    """生成 4行2列 top8 特征箱线图，并叠加输入样本的大圆点。"""

    rng = np.random.default_rng(20260603)
    fig, axes = plt.subplots(4, 2, figsize=(15.5, 19.5), dpi=180)
    axes_arr = axes.ravel()

    ok_color = "#2a6fbb"
    ng_color = "#d1495b"
    forward_marker = "#ffd166"
    reverse_marker = "#06d6a0"

    for idx, (ax, feature_info) in enumerate(zip(axes_arr, top_features), start=1):
        feature = str(feature_info["基础指标"])
        desc = str(feature_info["中文描述"])
        auc = feature_info.get("成对平均AUC", math.nan)

        groups = [
            training_values(feature_rows, "OK", "正转", feature),
            training_values(feature_rows, "NG", "正转", feature),
            training_values(feature_rows, "OK", "反转", feature),
            training_values(feature_rows, "NG", "反转", feature),
        ]
        positions = [1.0, 2.0, 4.0, 5.0]
        labels = ["OK\n正转", "NG\n正转", "OK\n反转", "NG\n反转"]
        colors = [ok_color, ng_color, ok_color, ng_color]

        box = ax.boxplot(
            groups,
            positions=positions,
            widths=0.55,
            patch_artist=True,
            showfliers=False,
            medianprops={"color": "#111111", "linewidth": 1.2},
            boxprops={"linewidth": 0.9},
            whiskerprops={"linewidth": 0.8},
            capprops={"linewidth": 0.8},
        )
        for patch, color in zip(box["boxes"], colors):
            patch.set_facecolor(color)
            patch.set_alpha(0.20)
            patch.set_edgecolor(color)

        if show_training_points:
            for xpos, arr, color in zip(positions, groups, colors):
                if arr.size == 0:
                    continue
                jitter = rng.normal(0.0, 0.045, arr.size)
                ax.scatter(np.full(arr.size, xpos) + jitter, arr, s=10, color=color, alpha=0.28, linewidths=0)

        sample_forward = float(input_features["正转"].get(feature, math.nan))
        sample_reverse = float(input_features["反转"].get(feature, math.nan))
        ax.scatter(
            [1.5],
            [sample_forward],
            s=170,
            marker="o",
            facecolor=forward_marker,
            edgecolor="#111111",
            linewidth=1.3,
            zorder=8,
            label="输入样本正转" if idx == 1 else None,
        )
        ax.scatter(
            [4.5],
            [sample_reverse],
            s=170,
            marker="o",
            facecolor=reverse_marker,
            edgecolor="#111111",
            linewidth=1.3,
            zorder=8,
            label="输入样本反转" if idx == 1 else None,
        )

        ax.axvline(3.0, color="#999999", linewidth=0.8, linestyle="--", alpha=0.55)
        ax.set_xlim(0.35, 5.65)
        ax.set_xticks(positions, labels, fontsize=8)
        ax.grid(True, axis="y", color="#d0d0d0", linewidth=0.45, alpha=0.65)
        if should_use_log_scale(groups, [sample_forward, sample_reverse]):
            ax.set_yscale("log")
            ax.set_ylabel("特征值(log)")
        else:
            ax.set_ylabel("特征值")
        ax.set_title(f"{idx}. {desc}\n{feature}  平均AUC={auc:.3f}", fontsize=9.5)

    for ax in axes_arr[len(top_features) :]:
        ax.axis("off")

    handles, legend_labels = axes_arr[0].get_legend_handles_labels()
    fig.legend(handles, legend_labels, loc="upper right", bbox_to_anchor=(0.985, 0.985), frameon=True)
    fig.suptitle(f"{sample_name} 的 top8 区分特征在训练集 OK/NG 分布中的位置", fontsize=16)
    fig.tight_layout(rect=(0, 0, 1, 0.965))
    output_png.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_png)
    plt.close(fig)


def feature_value_rows(top_features: list[dict[str, Any]], input_features: dict[str, dict[str, float]]) -> list[dict[str, Any]]:
    """整理当前输入样本的 top8 特征值，保存CSV方便复查。"""

    rows: list[dict[str, Any]] = []
    for idx, feature_info in enumerate(top_features, start=1):
        feature = str(feature_info["基础指标"])
        rows.append(
            {
                "序号": idx,
                "基础指标": feature,
                "中文描述": feature_info["中文描述"],
                "指标类型": feature_info["指标类型"],
                "成对平均AUC": feature_info["成对平均AUC"],
                "正转AUC": feature_info["正转AUC"],
                "反转AUC": feature_info["反转AUC"],
                "输入样本_正转特征值": input_features["正转"].get(feature, math.nan),
                "输入样本_反转特征值": input_features["反转"].get(feature, math.nan),
            }
        )
    return rows


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="输入正转/反转TDMS，生成top8特征箱线图定位图")
    parser.add_argument("tdms_a", type=Path, help="一个TDMS文件，文件名需包含正转或反转")
    parser.add_argument("tdms_b", type=Path, help="另一个TDMS文件，文件名需包含正转或反转")
    parser.add_argument("--feature-csv", type=Path, default=DEFAULT_FEATURE_CSV, help="电机级正反转特征CSV")
    parser.add_argument("--rank-csv", type=Path, default=DEFAULT_RANK_CSV, help="训练集基础指标区分度排序CSV")
    parser.add_argument("--split-csv", type=Path, default=DEFAULT_SPLIT_CSV, help="当前划分训练/测试CSV")
    parser.add_argument("--output-dir", type=Path, default=DEFAULT_OUTPUT_DIR, help="输出目录")
    parser.add_argument("--top-n", type=int, default=8, help="默认8；脚本会按4行2列绘图")
    parser.add_argument("--default-sample-rate", type=float, default=None, help="TDMS缺少采样率属性时使用")
    parser.add_argument("--no-training-points", action="store_true", help="只画箱线图，不显示训练样本散点")
    return parser.parse_args()


def main() -> int:
    configure_fonts()
    args = parse_args()
    if args.top_n != 8:
        print(f"提示：当前top_n={args.top_n}，但默认图版式是4行2列，建议保持8。")

    tdms_by_direction = resolve_tdms_pair(args.tdms_a, args.tdms_b)
    sample_name = normalize_sample_name(args.tdms_a, args.tdms_b)
    output_dir = args.output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)

    print("读取训练集缓存特征...")
    train_rows = load_training_rows(args.feature_csv.resolve(), args.split_csv.resolve())
    top_features = load_top_features(args.rank_csv.resolve(), train_rows, args.top_n)
    print("top特征:")
    for idx, feature_info in enumerate(top_features, start=1):
        print(f"  {idx}. {feature_info['基础指标']}  {feature_info['中文描述']}  AUC={feature_info['成对平均AUC']:.3f}")

    print("读取输入TDMS ch1并计算特征...")
    input_features = extract_input_features(tdms_by_direction, args.default_sample_rate)

    output_png = output_dir / f"{sample_name}_top8特征箱线图定位.png"
    values_csv = output_dir / f"{sample_name}_top8输入样本特征值.csv"
    features_csv = output_dir / f"{sample_name}_top8使用特征列表.csv"

    plot_feature_boxplots(
        feature_rows=train_rows,
        top_features=top_features,
        input_features=input_features,
        sample_name=sample_name,
        output_png=output_png,
        show_training_points=not args.no_training_points,
    )
    write_csv(values_csv, feature_value_rows(top_features, input_features))
    write_csv(features_csv, top_features)

    print(f"已保存箱线图: {output_png}")
    print(f"已保存输入样本特征值: {values_csv}")
    print(f"已保存top特征列表: {features_csv}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
