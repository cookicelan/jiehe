#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
Use the OK-only reference model to infer the 2026-6-4 collected TDMS data.

If the saved model does not exist yet, this script rebuilds it from the
training data used by ok_only_vibration_anomaly_experiment.py, saves it, and
then scores the target folder. The output includes an OK/NG boxplot where OK is
green and NG is red.
"""

from __future__ import annotations

from pathlib import Path
from typing import Dict, List, Sequence

import joblib
import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from tqdm import tqdm

import ok_only_vibration_anomaly_experiment as exp


# =============================================================================
# Configuration
# =============================================================================

TRAIN_DATA_ROOT = r"E:\李\BRC公司记录\公司安排\捷和电机测试\PCA_OK测试样本"
TARGET_DATA_ROOT = r"E:\李\BRC公司记录\公司安排\捷和电机测试\2026-6-4采集"

MODEL_PATH = Path("./ok_only_anomaly_results/ok_only_reference_model.joblib")
OUTPUT_DIR = Path("./ok_only_20260604_inference_results")
TARGET_RECURSIVE = False


def find_target_tdms_files(data_root: str, recursive: bool = TARGET_RECURSIVE) -> List[str]:
    root = Path(data_root)
    if not root.exists():
        return []
    iterator = root.rglob("*.tdms") if recursive else root.glob("*.tdms")
    return sorted(str(p) for p in iterator if p.is_file())


def train_and_save_model(model_path: Path) -> Dict[str, object]:
    print("Saved model not found. Rebuilding OK-only reference model...")
    bad_rows: List[Dict[str, object]] = []

    train_files = exp.find_tdms_files(TRAIN_DATA_ROOT)
    if not train_files:
        raise SystemExit(f"No TDMS files found in TRAIN_DATA_ROOT: {TRAIN_DATA_ROOT}")

    train_samples, duplicate_rows, conflict_rows = exp.build_motor_samples(train_files)
    train_sample_ids, split_mode = exp.choose_training_samples(train_samples)
    train_features = exp.collect_training_windows(train_samples, train_sample_ids, bad_rows)
    if train_features.empty:
        raise SystemExit("No training windows were extracted. Cannot build inference model.")

    detector = exp.SegmentWiseOKReferenceAnomalyDetector().fit(train_features)
    train_score_df, train_window_df = exp.score_motor_samples(detector, train_samples, bad_rows)
    thresholds = exp.build_thresholds(train_score_df, train_sample_ids)

    bundle = {
        "detector": detector,
        "thresholds": thresholds,
        "train_sample_ids": list(train_sample_ids),
        "split_mode": split_mode,
        "train_data_root": TRAIN_DATA_ROOT,
        "train_sample_count": len(train_samples),
        "train_window_count": len(train_features),
        "bad_rows": bad_rows,
        "duplicate_rows": duplicate_rows,
        "conflict_rows": conflict_rows,
    }
    model_path.parent.mkdir(parents=True, exist_ok=True)
    joblib.dump(bundle, model_path)
    print(f"Model saved: {model_path.resolve()}")
    return bundle


def load_or_train_model(model_path: Path) -> Dict[str, object]:
    if model_path.exists():
        print(f"Loading saved model: {model_path.resolve()}")
        return joblib.load(model_path)
    return train_and_save_model(model_path)


def plot_ok_ng_boxplot(sample_df: pd.DataFrame, thresholds: Dict[str, float], output_dir: Path) -> None:
    output_path = output_dir / "ok_ng_final_score_boxplot.png"
    df = sample_df[sample_df["final_score"].notna() & sample_df["label"].isin(["OK", "NG"])].copy()

    fig, ax = plt.subplots(figsize=(8, 5.5))
    if df.empty:
        ax.axis("off")
        ax.text(0.5, 0.55, "No OK/NG scored samples", ha="center", va="center", fontsize=14)
        ax.text(0.5, 0.4, "Check sample_scores_20260604.csv", ha="center", va="center", fontsize=10)
        fig.tight_layout()
        fig.savefig(output_path, dpi=160)
        plt.close(fig)
        return

    labels = [label for label in ["OK", "NG"] if label in set(df["label"])]
    colors = {"OK": "#2ca02c", "NG": "#d62728"}
    data = [df[df["label"] == label]["final_score"].astype(float).values for label in labels]

    try:
        box = ax.boxplot(data, tick_labels=labels, patch_artist=True, showfliers=True)
    except TypeError:
        box = ax.boxplot(data, labels=labels, patch_artist=True, showfliers=True)

    for patch, label in zip(box["boxes"], labels):
        patch.set_facecolor(colors[label])
        patch.set_alpha(0.35)
        patch.set_edgecolor(colors[label])
        patch.set_linewidth(1.5)
    for median in box["medians"]:
        median.set_color("#222222")
        median.set_linewidth(1.6)

    rng = np.random.default_rng(exp.RANDOM_STATE)
    for i, (label, values) in enumerate(zip(labels, data), start=1):
        x = np.full(len(values), i, dtype=float) + rng.normal(0, 0.035, len(values))
        ax.scatter(x, values, s=24, color=colors[label], alpha=0.8, edgecolors="white", linewidths=0.4)

    for name, value in thresholds.items():
        ax.axhline(float(value), linestyle="--", linewidth=1.0, alpha=0.65, label=f"threshold {name}")

    ok_count = int(np.sum(df["label"].values == "OK"))
    ng_count = int(np.sum(df["label"].values == "NG"))
    ax.set_title(f"2026-6-4 TDMS inference final_score by label  OK={ok_count}  NG={ng_count}")
    ax.set_xlabel("label")
    ax.set_ylabel("final_score")
    ax.grid(True, axis="y", alpha=0.28)
    if thresholds:
        ax.legend(loc="best", fontsize=8)
    fig.tight_layout()
    fig.savefig(output_path, dpi=160)
    plt.close(fig)


def plot_ok_ng_histogram(sample_df: pd.DataFrame, thresholds: Dict[str, float], output_dir: Path) -> None:
    output_path = output_dir / "ok_ng_final_score_histogram.png"
    df = sample_df[sample_df["final_score"].notna() & sample_df["label"].isin(["OK", "NG"])].copy()
    fig, ax = plt.subplots(figsize=(8, 5.5))
    colors = {"OK": "#2ca02c", "NG": "#d62728"}
    for label in ["OK", "NG"]:
        values = df[df["label"] == label]["final_score"].astype(float).values
        if values.size:
            ax.hist(values, bins=18, alpha=0.45, color=colors[label], label=label)
    for name, value in thresholds.items():
        ax.axvline(float(value), linestyle="--", linewidth=1.0, alpha=0.65, label=f"threshold {name}")
    ax.set_title("2026-6-4 final_score histogram")
    ax.set_xlabel("final_score")
    ax.set_ylabel("sample count")
    ax.grid(True, axis="y", alpha=0.28)
    ax.legend(loc="best", fontsize=8)
    fig.tight_layout()
    fig.savefig(output_path, dpi=160)
    plt.close(fig)


def write_summary(
    output_dir: Path,
    sample_df: pd.DataFrame,
    threshold_report: pd.DataFrame,
    target_file_count: int,
    target_sample_count: int,
    bundle: Dict[str, object],
) -> None:
    scored = sample_df[sample_df["final_score"].notna()].copy()
    ok_scores = scored[scored["label"] == "OK"]["final_score"].astype(float)
    ng_scores = scored[scored["label"] == "NG"]["final_score"].astype(float)
    lines = [
        "# 2026-6-4 OK-only model inference summary",
        "",
        f"- Target data root: `{TARGET_DATA_ROOT}`",
        f"- Target TDMS file count: {target_file_count}",
        f"- Target motor sample count: {target_sample_count}",
        f"- Scored motor sample count: {len(scored)}",
        f"- OK sample count: {len(ok_scores)}",
        f"- NG sample count: {len(ng_scores)}",
        f"- Model path: `{MODEL_PATH}`",
        f"- Model split mode: {bundle.get('split_mode', 'unknown')}",
        f"- Training data root: `{bundle.get('train_data_root', TRAIN_DATA_ROOT)}`",
        "",
        "## Score statistics",
        "",
        f"- OK median final_score: {'N/A' if ok_scores.empty else f'{ok_scores.median():.8g}'}",
        f"- NG median final_score: {'N/A' if ng_scores.empty else f'{ng_scores.median():.8g}'}",
        f"- OK mean final_score: {'N/A' if ok_scores.empty else f'{ok_scores.mean():.8g}'}",
        f"- NG mean final_score: {'N/A' if ng_scores.empty else f'{ng_scores.mean():.8g}'}",
        "",
        "## Threshold report",
        "",
    ]
    if threshold_report.empty:
        lines.append("No threshold report was generated.")
    else:
        for _, row in threshold_report.iterrows():
            auc = row.get("auc", np.nan)
            auc_text = "N/A" if not np.isfinite(float(auc)) else f"{float(auc):.4f}"
            lines.append(
                f"- {row['threshold_name']}={float(row['threshold_value']):.8g}: "
                f"OK_false_reject={float(row['all_ok_false_reject_rate']):.3g}, "
                f"NG_detection={float(row['ng_detection_rate']):.3g}, AUC={auc_text}"
            )
    lines.extend(["", "## Highest scoring samples", ""])
    for _, row in scored.sort_values("final_score", ascending=False).head(20).iterrows():
        lines.append(
            f"- {row['sample_id']} label={row['label']} final_score={float(row['final_score']):.8g} "
            f"source={row['final_score_source_direction']}"
        )
    (output_dir / "inference_summary.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> None:
    OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    bundle = load_or_train_model(MODEL_PATH)
    detector = bundle["detector"]
    thresholds = bundle.get("thresholds", {})

    target_files = find_target_tdms_files(TARGET_DATA_ROOT)
    if not target_files:
        raise SystemExit(f"No TDMS files found in TARGET_DATA_ROOT: {TARGET_DATA_ROOT}")

    print(f"Target TDMS files: {len(target_files)}")
    target_samples, duplicate_rows, conflict_rows = exp.build_motor_samples(target_files)
    print(f"Target motor samples: {len(target_samples)}")

    bad_rows: List[Dict[str, object]] = []
    sample_df, window_df = exp.score_motor_samples(detector, target_samples, bad_rows)
    sample_df = exp.add_threshold_predictions(sample_df, thresholds)
    threshold_report = exp.evaluate_thresholds(sample_df, thresholds)

    top_df = (
        window_df[window_df["window_score"].notna()]
        .sort_values(["sample_id", "window_score"], ascending=[True, False])
        .groupby("sample_id", as_index=False, group_keys=False)
        .head(exp.TOP_WINDOWS_PER_SAMPLE)
    )

    exp.write_csv(OUTPUT_DIR / "sample_scores_20260604.csv", sample_df, exp.SAMPLE_SCORE_COLUMNS)
    exp.write_csv(OUTPUT_DIR / "window_scores_20260604.csv", window_df, exp.WINDOW_SCORE_COLUMNS)
    exp.write_csv(OUTPUT_DIR / "top_anomaly_windows_20260604.csv", top_df, exp.WINDOW_SCORE_COLUMNS)
    exp.write_csv(OUTPUT_DIR / "threshold_report_20260604.csv", threshold_report)
    exp.write_csv(OUTPUT_DIR / "bad_files_20260604.csv", pd.DataFrame(bad_rows), exp.BAD_FILE_COLUMNS)
    exp.write_csv(OUTPUT_DIR / "duplicate_files_20260604.csv", pd.DataFrame(duplicate_rows), exp.DUPLICATE_FILE_COLUMNS)
    exp.write_csv(OUTPUT_DIR / "label_conflict_20260604.csv", pd.DataFrame(conflict_rows), exp.LABEL_CONFLICT_COLUMNS)

    plot_ok_ng_boxplot(sample_df, thresholds, OUTPUT_DIR)
    plot_ok_ng_histogram(sample_df, thresholds, OUTPUT_DIR)
    write_summary(OUTPUT_DIR, sample_df, threshold_report, len(target_files), len(target_samples), bundle)

    print("Inference finished.")
    print(f"Output directory: {OUTPUT_DIR.resolve()}")
    print(f"Boxplot: {(OUTPUT_DIR / 'ok_ng_final_score_boxplot.png').resolve()}")


if __name__ == "__main__":
    main()
