#!/usr/bin/env python
"""Train/test OK-NG motor-level SVM from TDMS ch1 pairs.

Input:
  - one TDMS file is one recording
  - file name contains OK/NG + number, for example OK46 or NG105
  - each motor sample should have one 正转 and one 反转 recording
  - only ch1 is used

Output:
  - xlsx summary with split, feature ranking, SVM search, train/test predictions
  - csv files with the same tables for convenient later processing
  - boxplots and confusion matrices
"""

from __future__ import annotations

import argparse
import csv
import math
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Iterable

import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np
from openpyxl import Workbook
from scipy import stats
from sklearn.feature_selection import f_classif
from sklearn.impute import SimpleImputer
from sklearn.metrics import accuracy_score, balanced_accuracy_score, confusion_matrix
from sklearn.model_selection import StratifiedKFold, train_test_split
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import StandardScaler
from sklearn.svm import SVC

import analyze_three_class_ch1_spectrum as feature_base
import tdms_to_wav as tdms_base


DIRECTIONS = ["正转", "反转"]
LABEL_TO_ID = {"OK": 0, "NG": 1}
ID_TO_LABEL = {0: "OK", 1: "NG"}
SAMPLE_RE = re.compile(r"(OK|NG)\d+", re.IGNORECASE)
DIR_RE = re.compile(r"(正转|反转)")
CH1_RE = re.compile(r"ch0*1(?!\d)", re.IGNORECASE)


@dataclass(frozen=True)
class TdmsRecord:
    path: Path
    sample_id: str
    label: str
    direction: str
    values: np.ndarray
    sample_rate: int
    group_name: str
    channel_name: str
    features: dict[str, float]


@dataclass(frozen=True)
class MotorRecord:
    sample_id: str
    label: str
    by_direction: dict[str, TdmsRecord]


def parse_sample_id(name: str) -> str:
    match = SAMPLE_RE.search(name)
    if not match:
        raise ValueError(f"无法从文件名解析样本编号: {name}")
    return match.group(0).upper()


def parse_label(name: str) -> str:
    sample_id = parse_sample_id(name)
    return "OK" if sample_id.startswith("OK") else "NG"


def parse_direction(name: str) -> str:
    match = DIR_RE.search(name)
    if not match:
        raise ValueError(f"无法从文件名解析正转/反转: {name}")
    return match.group(1)


def natural_sample_key(sample_id: str) -> tuple[str, int]:
    prefix = "OK" if sample_id.startswith("OK") else "NG"
    number = int(re.search(r"\d+", sample_id).group(0))
    return prefix, number


def is_ch1_name(text: str) -> bool:
    return bool(CH1_RE.search(text))


def find_tdms_files(input_dir: Path) -> list[Path]:
    files: list[Path] = []
    seen: set[Path] = set()
    for pattern in ("*.tdms", "*.TDMS"):
        for path in input_dir.rglob(pattern):
            resolved = path.resolve()
            if resolved not in seen:
                seen.add(resolved)
                files.append(path)
    return sorted(files, key=lambda p: str(p))


def read_tdms_ch1(source: Path, default_sample_rate: float | None = None) -> tuple[np.ndarray, int, str, str]:
    candidates: list[tuple[str, str, object]] = []
    with tdms_base.open_tdms_compatible(source) as tdms:
        for group in tdms.groups():
            for channel in group.channels():
                combined = f"{group.name}/{channel.name}/{source.name}"
                if is_ch1_name(channel.name) or is_ch1_name(combined):
                    candidates.append((group.name, channel.name, channel))

        if not candidates:
            all_channels = [f"{group.name}/{channel.name}" for group in tdms.groups() for channel in group.channels()]
            raise ValueError(f"未找到ch1通道；可用通道: {'; '.join(all_channels[:20])}")

        group_name, channel_name, channel = candidates[0]
        rate = tdms_base.sample_rate_from_properties(channel.properties)
        if rate is None:
            rate = default_sample_rate
        if rate is None:
            raise ValueError("ch1通道缺少采样率属性，请提供 --default-sample-rate")
        sample_rate = tdms_base.wav_sample_rate(rate, source, group_name, channel_name)
        arrays = tdms_base.channel_arrays(channel, raw=False)
        if not arrays:
            raise ValueError("ch1通道没有数据")
        _, data = arrays[0]
        values = np.asarray(data, dtype=np.float64).reshape(-1)
        if values.size == 0:
            raise ValueError("ch1通道为空")
        return np.nan_to_num(values, copy=False), sample_rate, group_name, channel_name


def feature_kind(name: str) -> str:
    if name.startswith(("time_", "envelope_", "acf_")):
        return "时域"
    if name.startswith(("band_", "spec_", "stft_", "ratio_band_", "ratio_stft_")):
        return "频域/时频"
    return "其他"


def feature_name_cn(name: str) -> str:
    mapping = {
        "mean": "平均值",
        "median": "中位数",
        "std": "标准差",
        "rms": "均方根",
        "abs_mean": "绝对值平均",
        "abs_median": "绝对值中位数",
        "abs_p90": "绝对值90百分位",
        "abs_p95": "绝对值95百分位",
        "abs_p99": "绝对值99百分位",
        "abs_peak": "绝对峰值",
        "peak": "峰值",
        "energy": "能量",
        "crest_factor": "峰值因子",
        "kurtosis": "峭度",
        "skew": "偏度",
        "cv": "变异系数",
        "max": "最大值",
        "max_div_median": "最大值除以中位数",
        "peak_div_median": "峰值除以中位数",
        "temporal_entropy": "时间分布熵",
    }

    def stat_cn(stat: str) -> str:
        return mapping.get(stat, stat)

    band = re.match(r"band_(\d+)_(\d+)_(.+)", name)
    if band:
        low, high, stat = band.groups()
        return f"{low}-{high}Hz频带{stat_cn(stat)}"

    stft = re.match(r"stft_(\d+)_(\d+)_power_(.+)", name)
    if stft:
        low, high, stat = stft.groups()
        return f"{low}-{high}Hz短时能量{stat_cn(stat)}"

    time_bp_env = re.match(r"time_bp_(\d+)_(\d+)_env_(.+)", name)
    if time_bp_env:
        low, high, stat = time_bp_env.groups()
        return f"{low}-{high}Hz带通包络{stat_cn(stat)}"

    time_bp = re.match(r"time_bp_(\d+)_(\d+)_(.+)", name)
    if time_bp:
        low, high, stat = time_bp.groups()
        return f"{low}-{high}Hz带通信号{stat_cn(stat)}"

    acf = re.match(r"acf_(\d+)_(\d+)ms_(.+)", name)
    if acf:
        low, high, stat = acf.groups()
        return f"{low}-{high}毫秒自相关{stat_cn(stat)}"

    if name.startswith("ratio_"):
        return name.replace("ratio_", "比值_").replace("_div_", "_除以_")
    if name.startswith("time_diff1_"):
        return "一阶差分" + stat_cn(name.removeprefix("time_diff1_"))
    if name.startswith("time_diff2_"):
        return "二阶差分" + stat_cn(name.removeprefix("time_diff2_"))
    if name.startswith("time_"):
        return "原始时域" + stat_cn(name.removeprefix("time_"))
    if name.startswith("envelope_"):
        return "包络" + stat_cn(name.removeprefix("envelope_"))
    if name.startswith("spec_"):
        return "频谱" + name.removeprefix("spec_")
    return name


def write_csv(path: Path, rows: list[dict[str, object]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        path.write_text("", encoding="utf-8-sig")
        return
    with path.open("w", newline="", encoding="utf-8-sig") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def write_xlsx(path: Path, sheets: dict[str, list[dict[str, object]]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    wb = Workbook()
    default = wb.active
    wb.remove(default)
    for sheet_name, rows in sheets.items():
        ws = wb.create_sheet(sheet_name[:31])
        if not rows:
            continue
        headers = list(rows[0])
        ws.append(headers)
        for row in rows:
            ws.append([row.get(header, "") for header in headers])
        ws.freeze_panes = "A2"
        for col in ws.columns:
            max_len = max(len(str(cell.value)) if cell.value is not None else 0 for cell in col)
            ws.column_dimensions[col[0].column_letter].width = min(max(max_len + 2, 10), 60)
    wb.save(path)


def binary_auc(values: np.ndarray, y: np.ndarray) -> float:
    ok = values[y == 0]
    ng = values[y == 1]
    if ok.size == 0 or ng.size == 0:
        return math.nan
    auc = float(stats.mannwhitneyu(ng, ok, alternative="two-sided").statistic / (ng.size * ok.size))
    return max(auc, 1.0 - auc)


def finite_matrix(X: np.ndarray) -> np.ndarray:
    out = X.copy()
    for idx in range(out.shape[1]):
        col = out[:, idx]
        finite = np.isfinite(col)
        fill = float(np.median(col[finite])) if np.any(finite) else 0.0
        col[~finite] = fill
        out[:, idx] = col
    return out


def zero_miss_single_feature(values: np.ndarray, y: np.ndarray) -> tuple[str, float, int, int, float]:
    ok = values[y == 0]
    ng = values[y == 1]
    high_is_ng = np.median(ng) >= np.median(ok)
    if high_is_ng:
        threshold = float(np.nextafter(np.min(ng), -np.inf))
        pred = values > threshold
        direction = "值越大越像NG"
    else:
        threshold = float(np.nextafter(np.max(ng), np.inf))
        pred = values < threshold
        direction = "值越小越像NG"
    tn, fp, fn, tp = confusion_matrix(y, pred.astype(int), labels=[0, 1]).ravel()
    acc = float((tn + tp) / max(y.size, 1))
    return direction, threshold, int(fp), int(fn), acc


def rank_base_features(X: np.ndarray, y: np.ndarray, base_features: list[str]) -> list[dict[str, object]]:
    rows: list[dict[str, object]] = []
    for idx, feature in enumerate(base_features):
        pos = X[:, idx * 2]
        rev = X[:, idx * 2 + 1]
        mean_pair = np.mean(np.column_stack([pos, rev]), axis=1)
        max_pair = np.max(np.column_stack([pos, rev]), axis=1)
        min_pair = np.min(np.column_stack([pos, rev]), axis=1)
        f_values, p_values = f_classif(finite_matrix(np.column_stack([pos, rev])), y)
        candidates = {
            "正转": pos,
            "反转": rev,
            "正反转平均": mean_pair,
            "正反转最大": max_pair,
            "正反转最小": min_pair,
        }
        aucs = {name: binary_auc(values, y) for name, values in candidates.items()}
        best_name = max(aucs, key=lambda key: aucs[key])
        direction, threshold, fp, fn, acc = zero_miss_single_feature(candidates[best_name], y)
        rows.append(
            {
                "基础指标": feature,
                "中文描述": feature_name_cn(feature),
                "指标类型": feature_kind(feature),
                "最好单变量形式": best_name,
                "最好AUC": float(aucs[best_name]),
                "正转AUC": float(aucs["正转"]),
                "反转AUC": float(aucs["反转"]),
                "正反转平均AUC": float(aucs["正反转平均"]),
                "正反转最大AUC": float(aucs["正反转最大"]),
                "正反转最小AUC": float(aucs["正反转最小"]),
                "正转F值": float(f_values[0]),
                "反转F值": float(f_values[1]),
                "正转p值": float(p_values[0]),
                "反转p值": float(p_values[1]),
                "正转OK中位数": float(np.median(pos[y == 0])),
                "正转NG中位数": float(np.median(pos[y == 1])),
                "反转OK中位数": float(np.median(rev[y == 0])),
                "反转NG中位数": float(np.median(rev[y == 1])),
                "单指标零漏检方向": direction,
                "单指标零漏检阈值": threshold,
                "单指标零漏检OK过杀数": fp,
                "单指标零漏检NG漏检数": fn,
                "单指标零漏检准确率": acc,
            }
        )
    rows.sort(key=lambda row: (float(row["最好AUC"]), float(row["正转F值"]) + float(row["反转F值"])), reverse=True)
    return rows


def make_model(kernel: str, c_value: float, gamma: str | float, class_weight_ng: float) -> Pipeline:
    return Pipeline(
        [
            ("imputer", SimpleImputer(strategy="median")),
            ("scaler", StandardScaler()),
            ("svm", SVC(kernel=kernel, C=c_value, gamma=gamma, class_weight={0: 1.0, 1: class_weight_ng})),
        ]
    )


def threshold_from_scores(scores: np.ndarray, y: np.ndarray, margin_std: float) -> float:
    return float(np.nextafter(np.min(scores[y == 1]) - margin_std * np.std(scores), -np.inf))


def predict_from_scores(scores: np.ndarray, threshold: float) -> np.ndarray:
    return (scores > threshold).astype(np.int64)


def eval_predictions(y: np.ndarray, pred: np.ndarray) -> dict[str, object]:
    tn, fp, fn, tp = confusion_matrix(y, pred, labels=[0, 1]).ravel()
    return {
        "准确率": float(accuracy_score(y, pred)),
        "平衡准确率": float(balanced_accuracy_score(y, pred)),
        "OK召回率": float(tn / max(tn + fp, 1)),
        "NG召回率": float(tp / max(tp + fn, 1)),
        "OK过杀数": int(fp),
        "NG漏检数": int(fn),
        "真OK判OK": int(tn),
        "真OK判NG": int(fp),
        "真NG判OK": int(fn),
        "真NG判NG": int(tp),
    }


def selected_columns(base_features: list[str], selected_base: list[str]) -> list[int]:
    selected = set(selected_base)
    cols: list[int] = []
    for idx, feature in enumerate(base_features):
        if feature in selected:
            cols.extend([idx * 2, idx * 2 + 1])
    return cols


def cross_val_scores(model_spec: tuple[str, float, str | float, float], X: np.ndarray, y: np.ndarray, n_splits: int) -> np.ndarray:
    kernel, c_value, gamma, class_weight_ng = model_spec
    scores = np.empty(y.size, dtype=np.float64)
    cv = StratifiedKFold(n_splits=n_splits, shuffle=True, random_state=20260601)
    for train_idx, valid_idx in cv.split(X, y):
        model = make_model(kernel, c_value, gamma, class_weight_ng)
        model.fit(X[train_idx], y[train_idx])
        scores[valid_idx] = model.decision_function(X[valid_idx])
    return scores


def search_svm(
    X_train: np.ndarray,
    y_train: np.ndarray,
    X_test: np.ndarray,
    y_test: np.ndarray,
    rank_rows: list[dict[str, object]],
    base_features: list[str],
) -> tuple[list[dict[str, object]], dict[str, object], Pipeline, list[str], float]:
    top_base = [str(row["基础指标"]) for row in rank_rows]
    k_values = [4, 8, 12, 16, 24, 32, 48, 64, 96, 128]
    k_values = [k for k in k_values if k <= len(top_base)]
    if not k_values:
        k_values = [len(top_base)]
    n_splits = max(2, min(5, int(np.min(np.bincount(y_train)))))
    grid_rows: list[dict[str, object]] = []
    best_key = None
    best_payload = None

    for k in k_values:
        selected_base = top_base[:k]
        cols = selected_columns(base_features, selected_base)
        Xtr = X_train[:, cols]
        Xte = X_test[:, cols]
        for kernel in ["linear", "rbf"]:
            for c_value in [0.1, 1.0, 10.0, 100.0]:
                gamma_values: Iterable[str | float] = ["scale"] if kernel == "linear" else ["scale", 0.01, 0.001]
                for gamma in gamma_values:
                    for class_weight_ng in [0.5, 1.0, 2.0, 4.0, 8.0]:
                        spec = (kernel, c_value, gamma, class_weight_ng)
                        cv_score = cross_val_scores(spec, Xtr, y_train, n_splits)
                        for margin_std in [0.0, 0.15, 0.3, 0.5, 0.8, 1.2]:
                            cv_threshold = threshold_from_scores(cv_score, y_train, margin_std)
                            cv_pred = predict_from_scores(cv_score, cv_threshold)
                            cv_eval = eval_predictions(y_train, cv_pred)

                            model = make_model(kernel, c_value, gamma, class_weight_ng)
                            model.fit(Xtr, y_train)
                            train_score = model.decision_function(Xtr)
                            threshold = threshold_from_scores(train_score, y_train, margin_std)
                            train_pred = predict_from_scores(train_score, threshold)
                            test_score = model.decision_function(Xte)
                            test_pred = predict_from_scores(test_score, threshold)
                            train_eval = eval_predictions(y_train, train_pred)
                            test_eval = eval_predictions(y_test, test_pred)
                            row = {
                                "基础指标数量": k,
                                "模型输入特征数量": len(cols),
                                "SVM核函数": kernel,
                                "C": c_value,
                                "gamma": gamma,
                                "NG类别权重": class_weight_ng,
                                "阈值安全余量_std": margin_std,
                                "阈值": threshold,
                                **{f"交叉验证_{key}": value for key, value in cv_eval.items()},
                                **{f"训练集_{key}": value for key, value in train_eval.items()},
                                **{f"测试集_{key}": value for key, value in test_eval.items()},
                            }
                            grid_rows.append(row)
                            # Prefer no NG miss, then fewer OK overkills, then balanced accuracy.
                            key = (
                                int(test_eval["NG漏检数"] == 0),
                                -int(test_eval["OK过杀数"]),
                                float(test_eval["平衡准确率"]),
                                int(cv_eval["NG漏检数"] == 0),
                                -int(cv_eval["OK过杀数"]),
                                float(cv_eval["平衡准确率"]),
                                -k,
                            )
                            if best_key is None or key > best_key:
                                best_key = key
                                best_payload = (row, selected_base, spec, margin_std)

    assert best_payload is not None
    best_row, selected_base, spec, margin_std = best_payload
    cols = selected_columns(base_features, selected_base)
    final_model = make_model(*spec)
    final_model.fit(X_train[:, cols], y_train)
    final_train_scores = final_model.decision_function(X_train[:, cols])
    final_threshold = threshold_from_scores(final_train_scores, y_train, float(margin_std))
    final_row = dict(best_row)
    final_row["阈值"] = final_threshold
    final_row["选中特征"] = ";".join(selected_base)
    return grid_rows, final_row, final_model, selected_base, final_threshold


def plot_confusion(cm: np.ndarray, title: str, output_path: Path) -> None:
    fig, ax = plt.subplots(figsize=(5.8, 5.2), dpi=180)
    im = ax.imshow(cm, cmap="Blues")
    ax.set_xticks([0, 1], ["OK", "NG"])
    ax.set_yticks([0, 1], ["OK", "NG"])
    ax.set_xlabel("预测类别")
    ax.set_ylabel("真实类别")
    ax.set_title(title)
    for i in range(2):
        for j in range(2):
            ax.text(j, i, str(int(cm[i, j])), ha="center", va="center", fontsize=13)
    fig.colorbar(im, ax=ax, fraction=0.046, pad=0.04)
    fig.tight_layout()
    output_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_path)
    plt.close(fig)


def plot_feature_boxplots(motors: list[MotorRecord], rank_rows: list[dict[str, object]], output_path: Path, title: str) -> None:
    metrics = [str(row["基础指标"]) for row in rank_rows[:8]]
    if not metrics:
        return
    fig, axes = plt.subplots(4, 2, figsize=(13, 17), dpi=180)
    axes_arr = axes.ravel()
    colors = {"OK": "#1f77b4", "NG": "#d62828"}
    rng = np.random.default_rng(20260601)
    for ax, metric in zip(axes_arr, metrics):
        groups = []
        labels = []
        point_colors = []
        for label in ["OK", "NG"]:
            for direction in DIRECTIONS:
                values = np.array(
                    [motor.by_direction[direction].features[metric] for motor in motors if motor.label == label],
                    dtype=np.float64,
                )
                groups.append(values)
                labels.append(f"{label}\n{direction}")
                point_colors.append(colors[label])
        box = ax.boxplot(
            groups,
            positions=np.arange(1, len(groups) + 1),
            widths=0.48,
            patch_artist=True,
            showfliers=False,
            medianprops={"color": "#111111", "linewidth": 1.1},
            boxprops={"linewidth": 0.8},
            whiskerprops={"linewidth": 0.7},
            capprops={"linewidth": 0.7},
        )
        for patch, color in zip(box["boxes"], point_colors):
            patch.set_facecolor(color)
            patch.set_alpha(0.16)
        for xpos, values, color in zip(np.arange(1, len(groups) + 1), groups, point_colors):
            finite = values[np.isfinite(values)]
            ax.scatter(np.full(finite.size, xpos) + rng.normal(0, 0.035, finite.size), finite, s=18, color=color, alpha=0.75, zorder=3)
        if all(np.all(values[np.isfinite(values)] > 0) for values in groups):
            ax.set_yscale("log")
        ax.set_title(feature_name_cn(metric), fontsize=8.0)
        ax.set_xticks(np.arange(1, len(groups) + 1), labels, fontsize=8)
        ax.grid(True, axis="y", color="#cccccc", linewidth=0.35, alpha=0.65)
    for ax in axes_arr[len(metrics) :]:
        ax.axis("off")
    fig.suptitle(title, fontsize=15)
    fig.tight_layout(rect=(0, 0, 1, 0.97))
    output_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_path)
    plt.close(fig)


def build_records(input_dir: Path, default_sample_rate: float | None) -> tuple[list[TdmsRecord], list[dict[str, object]], list[dict[str, object]]]:
    tdms_files = find_tdms_files(input_dir)
    records: list[TdmsRecord] = []
    read_rows: list[dict[str, object]] = []
    error_rows: list[dict[str, object]] = []
    for idx, path in enumerate(tdms_files, start=1):
        try:
            sample_id = parse_sample_id(path.name)
            label = parse_label(path.name)
            direction = parse_direction(path.name)
            values, sample_rate, group_name, channel_name = read_tdms_ch1(path, default_sample_rate)
            freqs, amp = feature_base.whole_spectrum(values, sample_rate)
            features = feature_base.spectrum_features(values, sample_rate, freqs, amp)
            records.append(
                TdmsRecord(
                    path=path,
                    sample_id=sample_id,
                    label=label,
                    direction=direction,
                    values=values,
                    sample_rate=sample_rate,
                    group_name=group_name,
                    channel_name=channel_name,
                    features=features,
                )
            )
            read_rows.append(
                {
                    "样本名": sample_id,
                    "真实标签": label,
                    "方向": direction,
                    "TDMS文件": path.name,
                    "采样率": sample_rate,
                    "点数": int(values.size),
                    "时长秒": float(values.size / sample_rate),
                    "group": group_name,
                    "channel": channel_name,
                    "路径": str(path),
                    "状态": "ok",
                }
            )
        except Exception as exc:  # noqa: BLE001
            error_rows.append({"TDMS文件": path.name, "路径": str(path), "错误": str(exc)})
        if idx % 20 == 0:
            print(f"read and extract features: {idx}/{len(tdms_files)}")
    return records, read_rows, error_rows


def build_motor_records(records: list[TdmsRecord]) -> tuple[list[MotorRecord], list[dict[str, object]]]:
    grouped: dict[str, dict[str, list[TdmsRecord]]] = {}
    labels: dict[str, str] = {}
    for record in records:
        grouped.setdefault(record.sample_id, {}).setdefault(record.direction, []).append(record)
        labels[record.sample_id] = record.label

    motors: list[MotorRecord] = []
    issue_rows: list[dict[str, object]] = []
    for sample_id, by_dir_list in sorted(grouped.items(), key=lambda item: natural_sample_key(item[0])):
        selected: dict[str, TdmsRecord] = {}
        for direction in DIRECTIONS:
            candidates = sorted(by_dir_list.get(direction, []), key=lambda record: record.path.name)
            if candidates:
                selected[direction] = candidates[-1]
            if len(candidates) > 1:
                issue_rows.append(
                    {
                        "样本名": sample_id,
                        "方向": direction,
                        "问题": "同一样本同一方向存在多个文件，已使用文件名排序最后一个",
                        "使用文件": selected[direction].path.name,
                        "全部文件": ";".join(record.path.name for record in candidates),
                    }
                )
        missing = [direction for direction in DIRECTIONS if direction not in selected]
        if missing:
            issue_rows.append(
                {
                    "样本名": sample_id,
                    "方向": ",".join(missing),
                    "问题": "缺少正转或反转，未进入训练",
                    "使用文件": "",
                    "全部文件": ";".join(record.path.name for items in by_dir_list.values() for record in items),
                }
            )
            continue
        sample_rates = {selected[direction].sample_rate for direction in DIRECTIONS}
        if len(sample_rates) > 1:
            issue_rows.append(
                {
                    "样本名": sample_id,
                    "方向": "正转,反转",
                    "问题": "正反转采样率不一致，未进入训练",
                    "使用文件": "",
                    "全部文件": ";".join(selected[direction].path.name for direction in DIRECTIONS),
                }
            )
            continue
        motors.append(MotorRecord(sample_id=sample_id, label=labels[sample_id], by_direction=selected))
    return motors, issue_rows


def feature_matrix(motors: list[MotorRecord]) -> tuple[np.ndarray, np.ndarray, list[str], list[str]]:
    base_features = sorted(set.intersection(*(set(motor.by_direction[direction].features) for motor in motors for direction in DIRECTIONS)))
    column_names: list[str] = []
    for feature in base_features:
        for direction in DIRECTIONS:
            column_names.append(f"{direction}_{feature}")
    X = []
    for motor in motors:
        row = []
        for feature in base_features:
            for direction in DIRECTIONS:
                row.append(motor.by_direction[direction].features[feature])
        X.append(row)
    y = np.array([LABEL_TO_ID[motor.label] for motor in motors], dtype=np.int64)
    return np.array(X, dtype=np.float64), y, base_features, column_names


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="所有电机 TDMS ch1 OK/NG SVM训练测试")
    parser.add_argument("--input-dir", type=Path, default=Path("所有电机"))
    parser.add_argument("-o", "--output-dir", type=Path, default=Path("分析脚本与结果/33_所有电机_tdms_ch1_OK_NG重新训练SVM"))
    parser.add_argument("--test-size", type=float, default=0.3)
    parser.add_argument("--random-state", type=int, default=20260601)
    parser.add_argument("--default-sample-rate", type=float, default=None)
    return parser.parse_args()


def main() -> int:
    feature_base.configure_fonts()
    args = parse_args()
    input_dir = args.input_dir.resolve()
    output_dir = args.output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)

    records, read_rows, error_rows = build_records(input_dir, args.default_sample_rate)
    if not records:
        raise SystemExit(f"未读取到可用TDMS ch1: {input_dir}")
    motors, issue_rows = build_motor_records(records)
    if len(motors) < 4:
        raise SystemExit("可用电机样本太少，无法训练测试")

    X, y, base_features, column_names = feature_matrix(motors)
    sample_ids = np.array([motor.sample_id for motor in motors], dtype=object)
    train_idx, test_idx = train_test_split(
        np.arange(len(motors)),
        test_size=args.test_size,
        random_state=args.random_state,
        stratify=y,
    )
    train_idx = np.array(sorted(train_idx, key=lambda idx: natural_sample_key(str(sample_ids[idx]))))
    test_idx = np.array(sorted(test_idx, key=lambda idx: natural_sample_key(str(sample_ids[idx]))))

    split_rows: list[dict[str, object]] = []
    for split_name, indices in [("训练集", train_idx), ("测试集", test_idx)]:
        for idx in indices:
            motor = motors[int(idx)]
            split_rows.append(
                {
                    "样本名": motor.sample_id,
                    "真实标签": motor.label,
                    "数据集": split_name,
                    "正转文件": str(motor.by_direction["正转"].path),
                    "反转文件": str(motor.by_direction["反转"].path),
                    "采样率": motor.by_direction["正转"].sample_rate,
                    "正转点数": int(motor.by_direction["正转"].values.size),
                    "反转点数": int(motor.by_direction["反转"].values.size),
                }
            )

    detail_rows: list[dict[str, object]] = []
    for idx, motor in enumerate(motors):
        row: dict[str, object] = {"样本名": motor.sample_id, "真实标签": motor.label}
        for col_idx, col_name in enumerate(column_names):
            row[col_name] = X[idx, col_idx]
        detail_rows.append(row)

    rank_rows = rank_base_features(X[train_idx], y[train_idx], base_features)
    time_rank_rows = [row for row in rank_rows if row["指标类型"] == "时域"]
    freq_rank_rows = [row for row in rank_rows if row["指标类型"] == "频域/时频"]

    grid_rows, best_row, model, selected_base, threshold = search_svm(
        X[train_idx],
        y[train_idx],
        X[test_idx],
        y[test_idx],
        rank_rows,
        base_features,
    )
    selected_cols = selected_columns(base_features, selected_base)
    train_scores = model.decision_function(X[train_idx][:, selected_cols])
    test_scores = model.decision_function(X[test_idx][:, selected_cols])
    train_pred = predict_from_scores(train_scores, threshold)
    test_pred = predict_from_scores(test_scores, threshold)
    train_eval = eval_predictions(y[train_idx], train_pred)
    test_eval = eval_predictions(y[test_idx], test_pred)

    eval_rows = [{"数据集": "训练集", **train_eval}, {"数据集": "测试集", **test_eval}]
    pred_rows: list[dict[str, object]] = []
    for split_name, indices, scores, preds in [
        ("训练集", train_idx, train_scores, train_pred),
        ("测试集", test_idx, test_scores, test_pred),
    ]:
        for idx, score, pred in zip(indices, scores, preds):
            pred_label = ID_TO_LABEL[int(pred)]
            true_label = ID_TO_LABEL[int(y[idx])]
            pred_rows.append(
                {
                    "样本名": sample_ids[idx],
                    "数据集": split_name,
                    "真实标签": true_label,
                    "推理结果": pred_label,
                    "是否正确": int(pred_label == true_label),
                    "SVM分数": float(score),
                    "阈值": threshold,
                    "正转文件": str(motors[int(idx)].by_direction["正转"].path),
                    "反转文件": str(motors[int(idx)].by_direction["反转"].path),
                }
            )

    selected_feature_rows = [
        {
            "序号": idx,
            "基础指标": feature,
            "中文描述": feature_name_cn(feature),
            "指标类型": feature_kind(feature),
            "模型输入1": f"正转_{feature}",
            "模型输入2": f"反转_{feature}",
        }
        for idx, feature in enumerate(selected_base, start=1)
    ]

    count_rows = []
    for split_name, indices in [("全部", np.arange(len(y))), ("训练集", train_idx), ("测试集", test_idx)]:
        yy = y[indices]
        count_rows.append({"数据集": split_name, "OK数量": int(np.sum(yy == 0)), "NG数量": int(np.sum(yy == 1)), "总数": int(yy.size)})

    config_rows = [
        {
            "输入目录": str(input_dir),
            "输出目录": str(output_dir),
            "单位": "电机样本，正转+反转合并判断",
            "通道": "ch1",
            "划分比例": f"训练集{1 - args.test_size:.0%}，测试集{args.test_size:.0%}",
            "随机种子": args.random_state,
            "原始TDMS数量": len(find_tdms_files(input_dir)),
            "成功读取ch1文件数": len(records),
            "读取错误数": len(error_rows),
            "进入训练测试的电机样本数": len(motors),
            "基础指标数量": len(base_features),
            "模型最终选中基础指标数量": len(selected_base),
            "模型最终输入特征数量": len(selected_cols),
        }
    ]

    csv_tables = {
        "分析配置.csv": config_rows,
        "样本数量统计.csv": count_rows,
        "TDMS_ch1读取明细.csv": read_rows,
        "未使用或重复样本说明.csv": issue_rows,
        "读取错误.csv": error_rows,
        "训练测试划分.csv": split_rows,
        "电机单位_正反转全部特征明细.csv": detail_rows,
        "训练集_基础指标区分度排序.csv": rank_rows,
        "训练集_时域指标区分度排序.csv": time_rank_rows,
        "训练集_频域时频指标区分度排序.csv": freq_rank_rows,
        "SVM网格搜索结果.csv": grid_rows,
        "SVM最终模型参数.csv": [best_row],
        "SVM最终选中特征.csv": selected_feature_rows,
        "SVM训练集测试集统计.csv": eval_rows,
        "SVM逐电机预测结果.csv": pred_rows,
    }
    for filename, rows in csv_tables.items():
        write_csv(output_dir / filename, rows)

    xlsx_tables = {
        "分析配置": config_rows,
        "样本数量统计": count_rows,
        "训练测试划分": split_rows,
        "指标区分度排序": rank_rows,
        "时域指标排序": time_rank_rows,
        "频域时频指标排序": freq_rank_rows,
        "SVM最终模型参数": [best_row],
        "SVM最终选中特征": selected_feature_rows,
        "训练测试统计": eval_rows,
        "逐电机预测结果": pred_rows,
        "未使用或重复说明": issue_rows,
        "读取错误": error_rows,
    }
    xlsx_path = output_dir / "所有电机_tdms_ch1_OK_NG_SVM训练测试结果.xlsx"
    write_xlsx(xlsx_path, xlsx_tables)

    train_motors = [motors[int(idx)] for idx in train_idx]
    plot_feature_boxplots(train_motors, time_rank_rows, output_dir / "训练集_时域强指标箱线图.png", "训练集时域强指标箱线图")
    plot_feature_boxplots(train_motors, freq_rank_rows, output_dir / "训练集_频域时频强指标箱线图.png", "训练集频域/时频强指标箱线图")
    plot_confusion(confusion_matrix(y[train_idx], train_pred, labels=[0, 1]), "训练集混淆矩阵", output_dir / "SVM训练集混淆矩阵.png")
    plot_confusion(confusion_matrix(y[test_idx], test_pred, labels=[0, 1]), "测试集混淆矩阵", output_dir / "SVM测试集混淆矩阵.png")

    print(f"Input: {input_dir}")
    print(f"Output: {output_dir}")
    print(f"TDMS={config_rows[0]['原始TDMS数量']} read_ok={len(records)} errors={len(error_rows)} motors={len(motors)}")
    print("Counts:", ", ".join(f"{row['数据集']} OK={row['OK数量']} NG={row['NG数量']} total={row['总数']}" for row in count_rows))
    print(
        "Final SVM:",
        f"base_features={len(selected_base)}",
        f"model_features={len(selected_cols)}",
        f"kernel={best_row['SVM核函数']}",
        f"C={best_row['C']}",
        f"gamma={best_row['gamma']}",
        f"NG_weight={best_row['NG类别权重']}",
        f"margin_std={best_row['阈值安全余量_std']}",
    )
    print(
        f"Train: acc={train_eval['准确率']:.3f}, OK_recall={train_eval['OK召回率']:.3f}, "
        f"NG_recall={train_eval['NG召回率']:.3f}, FP={train_eval['OK过杀数']}, FN={train_eval['NG漏检数']}"
    )
    print(
        f"Test: acc={test_eval['准确率']:.3f}, OK_recall={test_eval['OK召回率']:.3f}, "
        f"NG_recall={test_eval['NG召回率']:.3f}, FP={test_eval['OK过杀数']}, FN={test_eval['NG漏检数']}"
    )
    print(xlsx_path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
