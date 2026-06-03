#!/usr/bin/env python
"""【所有电机】正转/反转双特征 SVM 建模。

和“稳健组合特征”版本不同：
  - 不使用正反转平均、最小、最大、差值等合成特征；
  - 每个基础指标如果被选中，只把 正转_指标 和 反转_指标 作为两个输入特征；
  - 训练/测试随机划分 80%/20%；
  - SVM 类别权重固定 OK=1、NG=2；
  - 超参数和特征数量只在训练集内部交叉验证选择，测试集只做最终评估。
"""

from __future__ import annotations

import argparse
import csv
import math
from collections import Counter
from pathlib import Path
from typing import Iterable

import joblib
import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np
from openpyxl import Workbook
from scipy import stats
from sklearn.impute import SimpleImputer
from sklearn.metrics import accuracy_score, balanced_accuracy_score, confusion_matrix
from sklearn.model_selection import StratifiedKFold, train_test_split
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import RobustScaler
from sklearn.svm import SVC

import train_所有电机_tdms_ch1_ok_ng_svm as base


SCRIPT_DIR = Path(__file__).resolve().parent
WORK_ROOT = SCRIPT_DIR.parent.parent
DEFAULT_FEATURE_CSV = (
    WORK_ROOT
    / "分析脚本与结果"
    / "52_整理后所有电机_tdms_ch1_成套特征搜索_SVM_NG权重2"
    / "电机单位_正反转原始特征明细.csv"
)
DEFAULT_OUTPUT_DIR = WORK_ROOT / "分析脚本与结果" / "53_整理后所有电机_tdms_ch1_正反转双特征_SVM_NG权重2"

LABEL_TO_ID = {"OK": 0, "NG": 1}
ID_TO_LABEL = {0: "OK", 1: "NG"}
EPS = np.finfo(np.float64).eps


def read_csv_rows(path: Path) -> list[dict[str, str]]:
    with path.open("r", encoding="utf-8-sig", newline="") as fh:
        return list(csv.DictReader(fh))


def write_csv(path: Path, rows: list[dict[str, object]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        path.write_text("", encoding="utf-8-sig")
        return
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def write_xlsx(path: Path, sheets: dict[str, list[dict[str, object]]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    wb = Workbook()
    wb.remove(wb.active)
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
            ws.column_dimensions[col[0].column_letter].width = min(max(max_len + 2, 10), 70)
    wb.save(path)


def to_float(value: str) -> float:
    try:
        return float(value)
    except Exception:
        return math.nan


def base_feature_names(headers: Iterable[str]) -> list[str]:
    pos = {h.removeprefix("正转_") for h in headers if h.startswith("正转_")}
    rev = {h.removeprefix("反转_") for h in headers if h.startswith("反转_")}
    return sorted(pos & rev)


def build_pair_matrix(rows: list[dict[str, str]]) -> tuple[np.ndarray, np.ndarray, list[str], list[str], list[str], list[str]]:
    if not rows:
        raise SystemExit("特征明细表为空")
    bases = base_feature_names(rows[0].keys())
    sample_ids = [row["样本名"] for row in rows]
    labels = [row["真实标签"] for row in rows]
    y = np.array([LABEL_TO_ID[label] for label in labels], dtype=np.int64)
    columns: list[np.ndarray] = []
    column_names: list[str] = []
    for feature in bases:
        for direction in ["正转", "反转"]:
            column_name = f"{direction}_{feature}"
            columns.append(np.array([to_float(row.get(column_name, "")) for row in rows], dtype=np.float64))
            column_names.append(column_name)
    return np.column_stack(columns), y, bases, column_names, sample_ids, labels


def fill_finite(X: np.ndarray) -> np.ndarray:
    out = X.astype(np.float64, copy=True)
    for idx in range(out.shape[1]):
        col = out[:, idx]
        finite = np.isfinite(col)
        fill = float(np.nanmedian(col[finite])) if np.any(finite) else 0.0
        col[~finite] = fill
        out[:, idx] = col
    return out


def pair_indices(base_features: list[str], selected_base: list[str]) -> list[int]:
    selected = set(selected_base)
    indices: list[int] = []
    for idx, feature in enumerate(base_features):
        if feature in selected:
            indices.extend([idx * 2, idx * 2 + 1])
    return indices


def binary_auc(values: np.ndarray, y: np.ndarray) -> float:
    ok = values[y == 0]
    ng = values[y == 1]
    if ok.size == 0 or ng.size == 0:
        return math.nan
    auc = float(stats.mannwhitneyu(ng, ok, alternative="two-sided").statistic / (ng.size * ok.size))
    return max(auc, 1.0 - auc)


def robust_effect(values: np.ndarray, y: np.ndarray) -> float:
    ok = values[y == 0]
    ng = values[y == 1]
    iqr_ok = np.percentile(ok, 75) - np.percentile(ok, 25)
    iqr_ng = np.percentile(ng, 75) - np.percentile(ng, 25)
    return float(abs(np.median(ng) - np.median(ok)) / (0.5 * (iqr_ok + iqr_ng) + EPS))


def rank_base_features(X: np.ndarray, y: np.ndarray, base_features: list[str]) -> list[dict[str, object]]:
    Xf = fill_finite(X)
    rows: list[dict[str, object]] = []
    for idx, feature in enumerate(base_features):
        pos = Xf[:, idx * 2]
        rev = Xf[:, idx * 2 + 1]
        pos_auc = binary_auc(pos, y)
        rev_auc = binary_auc(rev, y)
        pair_score = 0.5 * (pos_auc + rev_auc)
        effect = 0.5 * (robust_effect(pos, y) + robust_effect(rev, y))
        rows.append(
            {
                "基础指标": feature,
                "中文描述": base.feature_name_cn(feature),
                "指标类型": base.feature_kind(feature),
                "正转AUC": pos_auc,
                "反转AUC": rev_auc,
                "成对平均AUC": pair_score,
                "成对稳健效应量": effect,
                "正转OK中位数": float(np.median(pos[y == 0])),
                "正转NG中位数": float(np.median(pos[y == 1])),
                "反转OK中位数": float(np.median(rev[y == 0])),
                "反转NG中位数": float(np.median(rev[y == 1])),
            }
        )
    rows.sort(key=lambda row: (float(row["成对平均AUC"]), float(row["成对稳健效应量"])), reverse=True)
    return rows


def select_base_by_rank(
    X_train: np.ndarray,
    rank_rows: list[dict[str, object]],
    base_features: list[str],
    k: int,
    corr_limit: float,
    feature_scope: str,
) -> list[str]:
    selected: list[str] = []
    Xf = fill_finite(X_train)
    for row in rank_rows:
        if feature_scope != "全部" and row["指标类型"] != feature_scope:
            continue
        feature = str(row["基础指标"])
        candidate_cols = pair_indices(base_features, [feature])
        if selected:
            existing_cols = pair_indices(base_features, selected)
            candidate_matrix = Xf[:, candidate_cols]
            existing_matrix = Xf[:, existing_cols]
            corr = np.corrcoef(np.column_stack([existing_matrix, candidate_matrix]), rowvar=False)
            cross = corr[: len(existing_cols), len(existing_cols) :]
            if np.any(np.abs(np.nan_to_num(cross, nan=0.0)) >= corr_limit):
                continue
        selected.append(feature)
        if len(selected) >= k:
            break
    return selected


def make_model(kernel: str, c_value: float, gamma: str | float) -> Pipeline:
    return Pipeline(
        [
            ("imputer", SimpleImputer(strategy="median")),
            ("scaler", RobustScaler()),
            ("svm", SVC(kernel=kernel, C=c_value, gamma=gamma, class_weight={0: 1.0, 1: 2.0})),
        ]
    )


def candidate_models() -> list[dict[str, object]]:
    rows: list[dict[str, object]] = []
    for c_value in [0.003, 0.01, 0.03, 0.1, 0.3, 1.0, 3.0]:
        rows.append({"SVM核函数": "linear", "C": c_value, "gamma": "scale", "OK权重": 1.0, "NG权重": 2.0})
    for c_value in [0.03, 0.1, 0.3, 1.0, 3.0]:
        for gamma in [0.0003, 0.001, 0.003, 0.01, "scale"]:
            rows.append({"SVM核函数": "rbf", "C": c_value, "gamma": gamma, "OK权重": 1.0, "NG权重": 2.0})
    return rows


def predict_score(model: Pipeline, X: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    scores = model.decision_function(X)
    return (scores > 0.0).astype(np.int64), scores


def eval_pred(y: np.ndarray, pred: np.ndarray) -> dict[str, object]:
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


def cv_evaluate(X: np.ndarray, y: np.ndarray, cols: list[int], spec: dict[str, object], seed: int) -> dict[str, object]:
    n_splits = max(2, min(5, int(np.min(np.bincount(y)))))
    cv = StratifiedKFold(n_splits=n_splits, shuffle=True, random_state=seed)
    pred = np.empty(y.size, dtype=np.int64)
    scores = np.empty(y.size, dtype=np.float64)
    for train_idx, valid_idx in cv.split(X, y):
        model = make_model(str(spec["SVM核函数"]), float(spec["C"]), spec["gamma"])
        model.fit(X[train_idx][:, cols], y[train_idx])
        pred[valid_idx], scores[valid_idx] = predict_score(model, X[valid_idx][:, cols])
    out = eval_pred(y, pred)
    out["CV折数"] = n_splits
    out["CV分数均值"] = float(np.mean(scores))
    out["CV分数标准差"] = float(np.std(scores))
    return out


def select_and_train(
    X_train: np.ndarray,
    y_train: np.ndarray,
    X_test: np.ndarray,
    y_test: np.ndarray,
    rank_rows: list[dict[str, object]],
    base_features: list[str],
    seed: int,
) -> tuple[list[dict[str, object]], dict[str, object], Pipeline, list[str], list[int]]:
    search_rows: list[dict[str, object]] = []
    best_key: tuple[float, ...] | None = None
    best_payload: tuple[dict[str, object], dict[str, object], list[str], list[int]] | None = None
    for feature_scope in ["全部", "频域/时频", "时域"]:
        for corr_limit in [0.75, 0.9]:
            for k in [4, 6, 8, 10, 12, 16, 24, 32]:
                selected_base = select_base_by_rank(X_train, rank_rows, base_features, k, corr_limit, feature_scope)
                if len(selected_base) < min(k, 4):
                    continue
                cols = pair_indices(base_features, selected_base)
                for spec in candidate_models():
                    cv_eval = cv_evaluate(X_train, y_train, cols, spec, seed)
                    row = {
                        "特征范围": feature_scope,
                        "目标基础指标数": k,
                        "实际基础指标数": len(selected_base),
                        "模型输入特征数": len(cols),
                        "相关系数上限": corr_limit,
                        **spec,
                        **{f"CV_{key}": value for key, value in cv_eval.items()},
                        "选中基础指标": ";".join(selected_base),
                    }
                    search_rows.append(row)
                    key = (
                        round(float(cv_eval["平衡准确率"]), 6),
                        round(float(cv_eval["准确率"]), 6),
                        round(float(cv_eval["NG召回率"]), 6),
                        -float(len(selected_base)),
                        -float(spec["C"]),
                        0.0 if spec["SVM核函数"] == "linear" else -1.0,
                    )
                    if best_key is None or key > best_key:
                        best_key = key
                        best_payload = (row, spec, selected_base, cols)
    if best_payload is None:
        raise RuntimeError("没有找到可训练模型")
    best_row, spec, selected_base, cols = best_payload
    model = make_model(str(spec["SVM核函数"]), float(spec["C"]), spec["gamma"])
    model.fit(X_train[:, cols], y_train)
    train_pred, train_scores = predict_score(model, X_train[:, cols])
    test_pred, test_scores = predict_score(model, X_test[:, cols])
    final_row = {
        **best_row,
        **{f"训练集_{key}": value for key, value in eval_pred(y_train, train_pred).items()},
        **{f"测试集_{key}": value for key, value in eval_pred(y_test, test_pred).items()},
        "训练集_SVM分数均值": float(np.mean(train_scores)),
        "测试集_SVM分数均值": float(np.mean(test_scores)),
    }
    return search_rows, final_row, model, selected_base, cols


def repeated_protocol(
    X: np.ndarray,
    y: np.ndarray,
    base_features: list[str],
    sample_ids: list[str],
    repeats: int,
    test_size: float,
    seed0: int,
) -> tuple[list[dict[str, object]], list[dict[str, object]], list[dict[str, object]], Counter[str]]:
    split_rows: list[dict[str, object]] = []
    pred_rows: list[dict[str, object]] = []
    search_rows_all: list[dict[str, object]] = []
    counter: Counter[str] = Counter()
    for repeat_idx in range(repeats):
        seed = seed0 + repeat_idx
        train_idx, test_idx = train_test_split(np.arange(y.size), test_size=test_size, random_state=seed, stratify=y)
        rank_rows = rank_base_features(X[train_idx], y[train_idx], base_features)
        search_rows, best_row, model, selected_base, cols = select_and_train(
            X[train_idx], y[train_idx], X[test_idx], y[test_idx], rank_rows, base_features, seed
        )
        counter.update(selected_base)
        for row in search_rows:
            search_rows_all.append({"重复序号": repeat_idx + 1, "随机种子": seed, **row})
        train_pred, train_scores = predict_score(model, X[train_idx][:, cols])
        test_pred, test_scores = predict_score(model, X[test_idx][:, cols])
        split_rows.append(
            {
                "重复序号": repeat_idx + 1,
                "随机种子": seed,
                "训练样本数": int(train_idx.size),
                "测试样本数": int(test_idx.size),
                "训练OK数": int(np.sum(y[train_idx] == 0)),
                "训练NG数": int(np.sum(y[train_idx] == 1)),
                "测试OK数": int(np.sum(y[test_idx] == 0)),
                "测试NG数": int(np.sum(y[test_idx] == 1)),
                **best_row,
            }
        )
        for split_name, idxs, preds, scores in [
            ("训练集", train_idx, train_pred, train_scores),
            ("测试集", test_idx, test_pred, test_scores),
        ]:
            for idx, pred, score in zip(idxs, preds, scores):
                true_label = ID_TO_LABEL[int(y[idx])]
                pred_label = ID_TO_LABEL[int(pred)]
                pred_rows.append(
                    {
                        "重复序号": repeat_idx + 1,
                        "随机种子": seed,
                        "样本名": sample_ids[int(idx)],
                        "数据集": split_name,
                        "真实标签": true_label,
                        "推理结果": pred_label,
                        "是否正确": "是" if true_label == pred_label else "否",
                        "SVM分数": float(score),
                    }
                )
        print(
            f"repeat {repeat_idx + 1}/{repeats}: "
            f"test_acc={best_row['测试集_准确率']:.3f}, "
            f"test_bal={best_row['测试集_平衡准确率']:.3f}, "
            f"OK_recall={best_row['测试集_OK召回率']:.3f}, "
            f"NG_recall={best_row['测试集_NG召回率']:.3f}, "
            f"base_features={best_row['实际基础指标数']}, model_features={best_row['模型输入特征数']}, "
            f"kernel={best_row['SVM核函数']}, C={best_row['C']}"
        )
    return split_rows, pred_rows, search_rows_all, counter


def summarize_splits(split_rows: list[dict[str, object]]) -> list[dict[str, object]]:
    metrics = [
        "测试集_准确率",
        "测试集_平衡准确率",
        "测试集_OK召回率",
        "测试集_NG召回率",
        "测试集_OK过杀数",
        "测试集_NG漏检数",
        "训练集_准确率",
        "训练集_平衡准确率",
    ]
    row: dict[str, object] = {"重复次数": len(split_rows)}
    for metric in metrics:
        values = np.array([float(r[metric]) for r in split_rows], dtype=np.float64)
        row[f"{metric}_平均"] = float(np.mean(values))
        row[f"{metric}_标准差"] = float(np.std(values))
        row[f"{metric}_最小"] = float(np.min(values))
        row[f"{metric}_最大"] = float(np.max(values))
    return [row]


def feature_frequency_rows(counter: Counter[str], repeats: int) -> list[dict[str, object]]:
    return [
        {
            "基础指标": feature,
            "中文描述": base.feature_name_cn(feature),
            "指标类型": base.feature_kind(feature),
            "入选次数": int(count),
            "入选比例": float(count / max(repeats, 1)),
        }
        for feature, count in counter.most_common()
    ]


def plot_top_boxplots(X: np.ndarray, y: np.ndarray, base_features: list[str], rank_rows: list[dict[str, object]], output_path: Path) -> None:
    base.feature_base.configure_fonts()
    top = [str(row["基础指标"]) for row in rank_rows[:8]]
    fig, axes = plt.subplots(4, 2, figsize=(13, 17), dpi=160)
    colors = {"OK": "#1f77b4", "NG": "#d62828"}
    rng = np.random.default_rng(20260601)
    for ax, feature in zip(axes.ravel(), top):
        idx = base_features.index(feature)
        positions = [1, 2, 3, 4]
        groups = [
            fill_finite(X)[:, idx * 2][y == 0],
            fill_finite(X)[:, idx * 2][y == 1],
            fill_finite(X)[:, idx * 2 + 1][y == 0],
            fill_finite(X)[:, idx * 2 + 1][y == 1],
        ]
        labels = ["正转OK", "正转NG", "反转OK", "反转NG"]
        group_colors = [colors["OK"], colors["NG"], colors["OK"], colors["NG"]]
        box = ax.boxplot(groups, positions=positions, widths=0.5, patch_artist=True, showfliers=False)
        for patch, color in zip(box["boxes"], group_colors):
            patch.set_facecolor(color)
            patch.set_alpha(0.18)
        for xpos, values, color in zip(positions, groups, group_colors):
            ax.scatter(np.full(values.size, xpos) + rng.normal(0, 0.035, values.size), values, s=14, color=color, alpha=0.72)
        ax.set_xticks(positions, labels, fontsize=8)
        ax.set_title(base.feature_name_cn(feature), fontsize=8)
        ax.grid(True, axis="y", color="#cccccc", linewidth=0.35, alpha=0.65)
    fig.suptitle("正转/反转双特征候选指标箱线图", fontsize=15)
    fig.tight_layout(rect=(0, 0, 1, 0.97))
    output_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_path)
    plt.close(fig)


def main() -> int:
    parser = argparse.ArgumentParser(description="所有电机 ch1 正转/反转双特征 SVM，NG权重2")
    parser.add_argument("--feature-csv", type=Path, default=DEFAULT_FEATURE_CSV)
    parser.add_argument("-o", "--output-dir", type=Path, default=DEFAULT_OUTPUT_DIR)
    parser.add_argument("--test-size", type=float, default=0.20)
    parser.add_argument("--random-state", type=int, default=20260601)
    parser.add_argument("--repeats", type=int, default=12)
    args = parser.parse_args()

    output_dir = args.output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)
    rows = read_csv_rows(args.feature_csv.resolve())
    X, y, base_features, column_names, sample_ids, labels = build_pair_matrix(rows)
    X = fill_finite(X)
    train_idx, test_idx = train_test_split(
        np.arange(y.size), test_size=args.test_size, random_state=args.random_state, stratify=y
    )
    rank_rows = rank_base_features(X[train_idx], y[train_idx], base_features)
    search_rows, best_row, model, selected_base, selected_cols = select_and_train(
        X[train_idx], y[train_idx], X[test_idx], y[test_idx], rank_rows, base_features, args.random_state
    )

    train_pred, train_scores = predict_score(model, X[train_idx][:, selected_cols])
    test_pred, test_scores = predict_score(model, X[test_idx][:, selected_cols])
    all_pred, all_scores = predict_score(model, X[:, selected_cols])
    eval_rows = [
        {"数据集": "训练集", **eval_pred(y[train_idx], train_pred)},
        {"数据集": "测试集", **eval_pred(y[test_idx], test_pred)},
        {"数据集": "全部样本", **eval_pred(y, all_pred)},
    ]
    split_rows = [
        {"样本名": sample_ids[int(idx)], "真实标签": labels[int(idx)], "数据集": split_name}
        for split_name, idxs in [("训练集", train_idx), ("测试集", test_idx)]
        for idx in idxs
    ]
    pred_rows: list[dict[str, object]] = []
    for split_name, idxs, preds, scores in [
        ("训练集", train_idx, train_pred, train_scores),
        ("测试集", test_idx, test_pred, test_scores),
    ]:
        for idx, pred, score in zip(idxs, preds, scores):
            true_label = labels[int(idx)]
            pred_label = ID_TO_LABEL[int(pred)]
            pred_rows.append(
                {
                    "样本名": sample_ids[int(idx)],
                    "数据集": split_name,
                    "真实标签": true_label,
                    "推理结果": pred_label,
                    "是否正确": "是" if true_label == pred_label else "否",
                    "SVM分数": float(score),
                }
            )
    selected_feature_rows = []
    for i, feature in enumerate(selected_base, start=1):
        selected_feature_rows.append(
            {
                "序号": i,
                "基础指标": feature,
                "中文描述": base.feature_name_cn(feature),
                "指标类型": base.feature_kind(feature),
                "模型输入1": f"正转_{feature}",
                "模型输入2": f"反转_{feature}",
            }
        )

    repeat_rows, repeat_pred_rows, repeat_search_rows, counter = repeated_protocol(
        X, y, base_features, sample_ids, args.repeats, args.test_size, args.random_state + 1000
    )
    summary_rows = summarize_splits(repeat_rows)
    freq_rows = feature_frequency_rows(counter, args.repeats)

    count_rows = []
    for name, idxs in [("全部样本", np.arange(y.size)), ("训练集", train_idx), ("测试集", test_idx)]:
        yy = y[idxs]
        count_rows.append({"数据集": name, "OK数量": int(np.sum(yy == 0)), "NG数量": int(np.sum(yy == 1)), "总数": int(yy.size)})
    config_rows = [
        {
            "特征明细来源": str(args.feature_csv.resolve()),
            "输出目录": str(output_dir),
            "电机样本数": int(y.size),
            "OK样本数": int(np.sum(y == 0)),
            "NG样本数": int(np.sum(y == 1)),
            "基础指标数": len(base_features),
            "原始输入列数": len(column_names),
            "划分比例": "训练集80%，测试集20%",
            "随机种子": args.random_state,
            "重复泛化检查次数": args.repeats,
            "类别权重": "OK=1, NG=2",
            "特征约束": "不取正反转平均/最小/最大/差值；每个基础指标只用正转、反转两个特征",
            "选模方式": "只用训练集内部交叉验证选择特征和超参数，测试集只做最终评估",
        }
    ]

    model_file = output_dir / "整理后所有电机_ch1_正反转双特征_SVM_NG权重2_最终模型.joblib"
    joblib.dump(
        {
            "model": model,
            "selected_base_features": selected_base,
            "selected_columns": selected_cols,
            "base_features": base_features,
            "column_names": column_names,
            "threshold": 0.0,
            "ok_class_weight": 1.0,
            "ng_class_weight": 2.0,
            "best_row": best_row,
            "feature_rule": "selected base feature expands to 正转_feature and 反转_feature",
        },
        model_file,
    )
    plot_top_boxplots(X[train_idx], y[train_idx], base_features, rank_rows, output_dir / "训练集_正反转双特征候选指标箱线图.png")

    write_csv(output_dir / "分析配置.csv", config_rows)
    write_csv(output_dir / "样本数量统计.csv", count_rows)
    write_csv(output_dir / "训练集_基础指标区分度排序.csv", rank_rows)
    write_csv(output_dir / "当前划分_SVM网格搜索明细.csv", search_rows)
    write_csv(output_dir / "当前划分_SVM最终模型参数.csv", [best_row])
    write_csv(output_dir / "当前划分_SVM最终选中特征.csv", selected_feature_rows)
    write_csv(output_dir / "当前划分_训练测试划分.csv", split_rows)
    write_csv(output_dir / "当前划分_逐电机预测结果.csv", pred_rows)
    write_csv(output_dir / "当前划分_混淆矩阵指标.csv", eval_rows)
    write_csv(output_dir / "重复划分_泛化汇总.csv", summary_rows)
    write_csv(output_dir / "重复划分_每次结果.csv", repeat_rows)
    write_csv(output_dir / "重复划分_逐电机预测结果.csv", repeat_pred_rows)
    write_csv(output_dir / "重复划分_特征入选频率.csv", freq_rows)
    write_csv(output_dir / "重复划分_网格搜索明细.csv", repeat_search_rows[:100000])

    xlsx_path = output_dir / "整理后所有电机_tdms_ch1_正反转双特征_SVM_NG权重2结果.xlsx"
    write_xlsx(
        xlsx_path,
        {
            "分析配置": config_rows,
            "样本数量统计": count_rows,
            "当前划分混淆矩阵": eval_rows,
            "当前划分最终参数": [best_row],
            "当前划分选中特征": selected_feature_rows,
            "当前划分预测结果": pred_rows,
            "基础指标区分度排序": rank_rows[:300],
            "重复划分泛化汇总": summary_rows,
            "重复划分每次结果": repeat_rows,
            "重复划分特征频率": freq_rows,
        },
    )

    print(f"saved: {xlsx_path}")
    for row in eval_rows:
        print(row)
    if summary_rows:
        print(summary_rows[0])
    print("best:", best_row)
    print(f"model: {model_file}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
