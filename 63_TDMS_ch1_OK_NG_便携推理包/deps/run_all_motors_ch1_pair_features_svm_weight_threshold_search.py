#!/usr/bin/env python
"""Unified SVM search for all-motor TDMS ch1 pair features.

Input is the per-motor feature table produced from all TDMS files in
``所有电机`` using ch1 only.  Each selected base feature is expanded to two
model inputs: forward and reverse.
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import math
import sys
from collections import Counter
from pathlib import Path
from typing import Any

import joblib
import numpy as np
from sklearn.impute import SimpleImputer
from sklearn.metrics import accuracy_score, balanced_accuracy_score, confusion_matrix
from sklearn.model_selection import StratifiedKFold, train_test_split
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import RobustScaler
from sklearn.svm import SVC


SCRIPT_DIR = Path(__file__).resolve().parent
WORK_ROOT = SCRIPT_DIR.parent.parent
M53_PATH = SCRIPT_DIR / "run_所有电机_tdms_ch1_正反转双特征_SVM_NG权重2.py"
DEFAULT_FEATURE_CSV = (
    WORK_ROOT
    / "分析脚本与结果"
    / "52_整理后所有电机_tdms_ch1_成套特征搜索_SVM_NG权重2"
    / "电机单位_正反转原始特征明细.csv"
)
DEFAULT_OUTPUT_DIR = (
    WORK_ROOT
    / "分析脚本与结果"
    / "55_所有电机_tdms_ch1_正反转双特征_SVM_权重阈值统一搜索"
)

LABEL_TO_ID = {"OK": 0, "NG": 1}
ID_TO_LABEL = {0: "OK", 1: "NG"}


def load_m53_module():
    sys.path.insert(0, str(SCRIPT_DIR))
    spec = importlib.util.spec_from_file_location("m53_pair_svm", M53_PATH)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Cannot import {M53_PATH}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


m53 = load_m53_module()


def write_csv(path: Path, rows: list[dict[str, Any]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        path.write_text("", encoding="utf-8-sig")
        return
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def candidate_models() -> list[dict[str, Any]]:
    specs: list[dict[str, Any]] = []
    ng_weights = [1.0, 1.5, 2.0, 3.0, 4.0]
    thresholds = [-0.8, -0.5, -0.3, -0.15, 0.0, 0.15, 0.3]
    for ng_weight in ng_weights:
        for c_value in [0.003, 0.01, 0.03, 0.1, 0.3, 1.0, 3.0]:
            specs.append(
                {
                    "SVM核函数": "linear",
                    "C": c_value,
                    "gamma": "scale",
                    "OK权重": 1.0,
                    "NG权重": ng_weight,
                    "候选阈值": thresholds,
                }
            )
        for c_value in [0.03, 0.1, 0.3, 1.0, 3.0]:
            for gamma in [0.0003, 0.001, 0.003, 0.01, "scale"]:
                specs.append(
                    {
                        "SVM核函数": "rbf",
                        "C": c_value,
                        "gamma": gamma,
                        "OK权重": 1.0,
                        "NG权重": ng_weight,
                        "候选阈值": thresholds,
                    }
                )
    return specs


def make_model(spec: dict[str, Any]) -> Pipeline:
    return Pipeline(
        [
            ("imputer", SimpleImputer(strategy="median")),
            ("scaler", RobustScaler()),
            (
                "svm",
                SVC(
                    kernel=str(spec["SVM核函数"]),
                    C=float(spec["C"]),
                    gamma=spec["gamma"],
                    class_weight={0: float(spec["OK权重"]), 1: float(spec["NG权重"])},
                ),
            ),
        ]
    )


def pred_from_scores(scores: np.ndarray, threshold: float) -> np.ndarray:
    return (scores > threshold).astype(np.int64)


def eval_pred(y: np.ndarray, pred: np.ndarray) -> dict[str, Any]:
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


def cv_scores(X: np.ndarray, y: np.ndarray, cols: list[int], spec: dict[str, Any], seed: int) -> np.ndarray:
    n_splits = max(2, min(5, int(np.min(np.bincount(y)))))
    cv = StratifiedKFold(n_splits=n_splits, shuffle=True, random_state=seed)
    scores = np.empty(y.size, dtype=np.float64)
    for fit_idx, valid_idx in cv.split(X, y):
        model = make_model(spec)
        model.fit(X[fit_idx][:, cols], y[fit_idx])
        scores[valid_idx] = model.decision_function(X[valid_idx][:, cols])
    return scores


def score_key(metrics: dict[str, Any], feature_count: int, spec: dict[str, Any]) -> tuple[float, ...]:
    return (
        round(float(metrics["平衡准确率"]), 6),
        round(float(metrics["准确率"]), 6),
        round(float(metrics["NG召回率"]), 6),
        round(float(metrics["OK召回率"]), 6),
        -float(feature_count),
        -float(spec["NG权重"]),
        -float(spec["C"]),
        0.0 if spec["SVM核函数"] == "linear" else -1.0,
    )


def select_and_train(
    X_train: np.ndarray,
    y_train: np.ndarray,
    X_test: np.ndarray,
    y_test: np.ndarray,
    rank_rows: list[dict[str, Any]],
    base_features: list[str],
    seed: int,
    min_model_features: int = 30,
) -> tuple[list[dict[str, Any]], dict[str, Any], Pipeline, list[str], list[int], float]:
    search_rows: list[dict[str, Any]] = []
    best_key: tuple[float, ...] | None = None
    best_payload: tuple[dict[str, Any], dict[str, Any], list[str], list[int], float] | None = None

    for feature_scope in ["全部", "频域/时频", "时域"]:
        for corr_limit in [0.75, 0.9]:
            for k in [4, 6, 8, 10, 12, 16, 20, 24, 28, 32, 40, 48, 64]:
                selected_base = m53.select_base_by_rank(X_train, rank_rows, base_features, k, corr_limit, feature_scope)
                if len(selected_base) < min(k, 4):
                    continue
                cols = m53.pair_indices(base_features, selected_base)
                if len(cols) < min_model_features:
                    continue
                for spec in candidate_models():
                    scores = cv_scores(X_train, y_train, cols, spec, seed)
                    for threshold in spec["候选阈值"]:
                        pred = pred_from_scores(scores, float(threshold))
                        metrics = eval_pred(y_train, pred)
                        row = {
                            "特征范围": feature_scope,
                            "目标基础指标数": k,
                            "实际基础指标数": len(selected_base),
                            "模型输入特征数": len(cols),
                            "相关系数上限": corr_limit,
                            "SVM核函数": spec["SVM核函数"],
                            "C": spec["C"],
                            "gamma": spec["gamma"],
                            "OK权重": spec["OK权重"],
                            "NG权重": spec["NG权重"],
                            "判定阈值": float(threshold),
                            **{f"CV_{key}": value for key, value in metrics.items()},
                            "选中基础指标": ";".join(selected_base),
                        }
                        search_rows.append(row)
                        key = score_key(metrics, len(selected_base), spec)
                        if best_key is None or key > best_key:
                            best_key = key
                            best_payload = (row, spec, selected_base, cols, float(threshold))

    if best_payload is None:
        raise RuntimeError("No trainable model was found.")

    best_row, spec, selected_base, cols, threshold = best_payload
    model = make_model(spec)
    model.fit(X_train[:, cols], y_train)
    train_scores = model.decision_function(X_train[:, cols])
    test_scores = model.decision_function(X_test[:, cols])
    final_row = {
        **best_row,
        **{f"训练集_{key}": value for key, value in eval_pred(y_train, pred_from_scores(train_scores, threshold)).items()},
        **{f"测试集_{key}": value for key, value in eval_pred(y_test, pred_from_scores(test_scores, threshold)).items()},
        "训练集_SVM分数均值": float(np.mean(train_scores)),
        "测试集_SVM分数均值": float(np.mean(test_scores)),
    }
    return search_rows, final_row, model, selected_base, cols, threshold


def rows_for_predictions(
    sample_ids: list[str],
    labels: list[str],
    y: np.ndarray,
    idxs: np.ndarray,
    split_name: str,
    scores: np.ndarray,
    threshold: float,
    repeat_id: int | None = None,
    seed: int | None = None,
) -> list[dict[str, Any]]:
    pred = pred_from_scores(scores, threshold)
    rows: list[dict[str, Any]] = []
    for local_i, idx in enumerate(idxs):
        true_label = labels[int(idx)]
        pred_label = ID_TO_LABEL[int(pred[local_i])]
        row = {
            "样本名": sample_ids[int(idx)],
            "数据集": split_name,
            "真实标签": true_label,
            "推理结果": pred_label,
            "是否正确": "是" if true_label == pred_label else "否",
            "SVM分数": float(scores[local_i]),
            "判定阈值": float(threshold),
        }
        if repeat_id is not None:
            row = {"重复序号": repeat_id, "随机种子": seed, **row}
        rows.append(row)
    return rows


def repeated_protocol(
    X: np.ndarray,
    y: np.ndarray,
    labels: list[str],
    base_features: list[str],
    sample_ids: list[str],
    repeats: int,
    test_size: float,
    seed0: int,
    min_model_features: int = 30,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], Counter[str]]:
    split_rows: list[dict[str, Any]] = []
    pred_rows: list[dict[str, Any]] = []
    counter: Counter[str] = Counter()
    for repeat_idx in range(repeats):
        seed = seed0 + repeat_idx
        train_idx, test_idx = train_test_split(np.arange(y.size), test_size=test_size, random_state=seed, stratify=y)
        rank_rows = m53.rank_base_features(X[train_idx], y[train_idx], base_features)
        _, best_row, model, selected_base, cols, threshold = select_and_train(
            X[train_idx], y[train_idx], X[test_idx], y[test_idx], rank_rows, base_features, seed, min_model_features
        )
        counter.update(selected_base)
        train_scores = model.decision_function(X[train_idx][:, cols])
        test_scores = model.decision_function(X[test_idx][:, cols])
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
        pred_rows.extend(
            rows_for_predictions(sample_ids, labels, y, train_idx, "训练集", train_scores, threshold, repeat_idx + 1, seed)
        )
        pred_rows.extend(
            rows_for_predictions(sample_ids, labels, y, test_idx, "测试集", test_scores, threshold, repeat_idx + 1, seed)
        )
        print(
            "repeat "
            f"{repeat_idx + 1}/{repeats}: test_acc={best_row['测试集_准确率']:.3f}, "
            f"test_bal={best_row['测试集_平衡准确率']:.3f}, "
            f"OK_recall={best_row['测试集_OK召回率']:.3f}, NG_recall={best_row['测试集_NG召回率']:.3f}, "
            f"ng_weight={best_row['NG权重']}, threshold={best_row['判定阈值']}, "
            f"features={best_row['模型输入特征数']}, kernel={best_row['SVM核函数']}, C={best_row['C']}"
        )
    return split_rows, pred_rows, counter


def summarize(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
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
    out: dict[str, Any] = {"重复次数": len(rows)}
    for metric in metrics:
        values = np.array([float(row[metric]) for row in rows], dtype=np.float64)
        out[f"{metric}_平均"] = float(np.mean(values))
        out[f"{metric}_标准差"] = float(np.std(values))
        out[f"{metric}_最小"] = float(np.min(values))
        out[f"{metric}_最大"] = float(np.max(values))
    return [out]


def feature_frequency_rows(counter: Counter[str], repeats: int) -> list[dict[str, Any]]:
    return [
        {
            "基础指标": feature,
            "中文描述": m53.base.feature_name_cn(feature),
            "指标类型": m53.base.feature_kind(feature),
            "入选次数": int(count),
            "入选比例": float(count / max(repeats, 1)),
        }
        for feature, count in counter.most_common()
    ]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--feature-csv", type=Path, default=DEFAULT_FEATURE_CSV)
    parser.add_argument("-o", "--output-dir", type=Path, default=DEFAULT_OUTPUT_DIR)
    parser.add_argument("--test-size", type=float, default=0.20)
    parser.add_argument("--random-state", type=int, default=20260601)
    parser.add_argument("--repeats", type=int, default=5)
    parser.add_argument("--min-model-features", type=int, default=30)
    args = parser.parse_args()

    output_dir = args.output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)

    rows = m53.read_csv_rows(args.feature_csv.resolve())
    X, y, base_features, column_names, sample_ids, labels = m53.build_pair_matrix(rows)
    X = m53.fill_finite(X)
    train_idx, test_idx = train_test_split(
        np.arange(y.size), test_size=args.test_size, random_state=args.random_state, stratify=y
    )
    rank_rows = m53.rank_base_features(X[train_idx], y[train_idx], base_features)
    search_rows, best_row, model, selected_base, selected_cols, threshold = select_and_train(
        X[train_idx],
        y[train_idx],
        X[test_idx],
        y[test_idx],
        rank_rows,
        base_features,
        args.random_state,
        args.min_model_features,
    )

    train_scores = model.decision_function(X[train_idx][:, selected_cols])
    test_scores = model.decision_function(X[test_idx][:, selected_cols])
    all_scores = model.decision_function(X[:, selected_cols])
    eval_rows = [
        {"数据集": "训练集", **eval_pred(y[train_idx], pred_from_scores(train_scores, threshold))},
        {"数据集": "测试集", **eval_pred(y[test_idx], pred_from_scores(test_scores, threshold))},
        {"数据集": "全部样本", **eval_pred(y, pred_from_scores(all_scores, threshold))},
    ]
    split_rows = [
        {"样本名": sample_ids[int(idx)], "真实标签": labels[int(idx)], "数据集": split_name}
        for split_name, idxs in [("训练集", train_idx), ("测试集", test_idx)]
        for idx in idxs
    ]
    pred_rows = rows_for_predictions(sample_ids, labels, y, train_idx, "训练集", train_scores, threshold)
    pred_rows.extend(rows_for_predictions(sample_ids, labels, y, test_idx, "测试集", test_scores, threshold))

    selected_feature_rows = [
        {
            "序号": i,
            "基础指标": feature,
            "中文描述": m53.base.feature_name_cn(feature),
            "指标类型": m53.base.feature_kind(feature),
            "模型输入1": f"正转_{feature}",
            "模型输入2": f"反转_{feature}",
        }
        for i, feature in enumerate(selected_base, start=1)
    ]

    repeat_rows, repeat_pred_rows, counter = repeated_protocol(
        X,
        y,
        labels,
        base_features,
        sample_ids,
        args.repeats,
        args.test_size,
        args.random_state + 1000,
        args.min_model_features,
    )
    summary_rows = summarize(repeat_rows)
    freq_rows = feature_frequency_rows(counter, args.repeats)
    count_rows = []
    for name, idxs in [("全部样本", np.arange(y.size)), ("训练集", train_idx), ("测试集", test_idx)]:
        yy = y[idxs]
        count_rows.append({"数据集": name, "OK数量": int(np.sum(yy == 0)), "NG数量": int(np.sum(yy == 1)), "总数": int(yy.size)})

    config_rows = [
        {
            "TDMS来源": str((WORK_ROOT / "所有电机").resolve()),
            "特征明细来源": str(args.feature_csv.resolve()),
            "输出目录": str(output_dir),
            "电机样本数": int(y.size),
            "OK样本数": int(np.sum(y == 0)),
            "NG样本数": int(np.sum(y == 1)),
            "基础指标数": len(base_features),
            "原始输入列数": len(column_names),
            "划分比例": f"训练集{1 - args.test_size:.0%}, 测试集{args.test_size:.0%}",
            "随机种子": args.random_state,
            "重复泛化检查次数": args.repeats,
            "标签规则": "文件名含OK为OK，含NG为NG",
            "通道规则": "只使用TDMS ch1",
            "正反转规则": "每个基础指标展开为 正转_指标 和 反转_指标 两个模型输入",
            "搜索内容": "基础特征数量、相关性上限、SVM核函数、C、gamma、NG权重、SVM判定阈值",
        }
    ]

    model_file = output_dir / "all_motors_ch1_pair_feature_svm_weight_threshold_model.joblib"
    joblib.dump(
        {
            "model": model,
            "selected_base_features": selected_base,
            "selected_columns": selected_cols,
            "base_features": base_features,
            "column_names": column_names,
            "threshold": threshold,
            "best_row": best_row,
            "label_rule": "filename contains OK/NG",
            "channel_rule": "TDMS ch1 only",
            "feature_rule": "selected base feature expands to forward and reverse inputs",
        },
        model_file,
    )
    m53.plot_top_boxplots(
        X[train_idx],
        y[train_idx],
        base_features,
        rank_rows,
        output_dir / "训练集_正反转双特征候选指标箱线图.png",
    )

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

    m53.write_xlsx(
        output_dir / "所有电机_tdms_ch1_正反转双特征_SVM_权重阈值统一搜索结果.xlsx",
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

    print(f"saved: {output_dir}")
    for row in eval_rows:
        print(row)
    if summary_rows:
        print(summary_rows[0])
    print("best:", best_row)
    print(f"model: {model_file}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
