#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""输入正转/反转两个 TDMS 文件，使用 ch1 做 OK/NG 推理。

这个脚本对应“NG全部检出”标准：
    - 目标是尽量保证 NG 不漏检，也就是把真实 NG 全部判出来；
    - 代价是会有更多 OK 被判成 NG，这个叫 OK 过杀；
    - 当前固定参数来自前面搜索结果：
        SVM核函数 = rbf
        C = 3.0
        gamma = scale
        OK权重 = 1.0
        NG权重 = 8.0
        判定阈值 = -0.02538463467964203

输入约定：
    第 1 个位置参数必须是“正转”TDMS；
    第 2 个位置参数必须是“反转”TDMS；
    脚本不会从文件名里取 OK/NG 标签，文件名只用于显示路径；
    每个 TDMS 只读取 ch1，其它通道完全不参与推理。

推理流程：
    1. 从两个 TDMS 文件中分别读取 ch1；
    2. 调用 audio_indicator_functions.py 提取训练时用过的所有指标；
    3. 按训练时的顺序拼成一行特征：
           正转_指标1, 反转_指标1, 正转_指标2, 反转_指标2, ...
    4. 只取训练阶段最终选中的 32 个基础指标，也就是 64 个模型输入；
    5. 用固定 SVM 模型算 decision_function 分数；
    6. 分数 > 阈值 判 NG，否则判 OK。

依赖说明：
    运行直接需要 numpy、scipy、scikit-learn、joblib、nptdms、soundfile。
    由于脚本会导入训练阶段的辅助脚本，当前项目里还会间接导入
    matplotlib、openpyxl。
    另外还需要本项目里的 audio_indicator_functions.py、
    tdms_to_wav.py、train_所有电机_tdms_ch1_ok_ng_svm.py、
    analyze_three_class_ch1_spectrum.py、
    run_all_motors_ch1_pair_features_svm_weight_threshold_search.py。
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import joblib
import numpy as np
from sklearn.impute import SimpleImputer
from sklearn.metrics import accuracy_score, balanced_accuracy_score, confusion_matrix
from sklearn.model_selection import train_test_split
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import RobustScaler
from sklearn.svm import SVC


# 当前脚本在“便携推理包”的根目录下。
# 这个包可以整体复制给别人；脚本只在包内部寻找依赖文件。
SCRIPT_DIR = Path(__file__).resolve().parent
PACKAGE_ROOT = SCRIPT_DIR

# 便携包目录结构：
#   data   : 训练阶段生成的电机级正反转特征CSV，只有 --rebuild-model 时才需要；
#   models : 已训练好的两个推理模型，以及原始模型的特征选择信息；
#   deps   : 推理时会导入的本地辅助脚本。
DATA_DIR = PACKAGE_ROOT / "data"
MODEL_DIR = PACKAGE_ROOT / "models"
DEPS_DIR = PACKAGE_ROOT / "deps"
RESULT_DIR = MODEL_DIR
FEATURE_CSV = DATA_DIR / "电机单位_正反转_audio_indicator原始特征明细.csv"
SOURCE_MODEL_FILE = MODEL_DIR / "all_motors_ch1_pair_feature_svm_weight_threshold_model.joblib"

# sklearn 里的 SVC 用数字标签训练。
# 这里固定 0 表示 OK，1 表示 NG；后面 decision_function 分数越大越偏向 NG。
LABEL_TO_ID = {"OK": 0, "NG": 1}
ID_TO_LABEL = {0: "OK", 1: "NG"}


@dataclass(frozen=True)
class InferenceConfig:
    """一个推理标准的全部可变配置。

    两个脚本的主体流程完全一样，差别只在“NG权重”和“判定阈值”。
    所以这里用一个配置对象表示不同标准：
        - ng_zero_miss：尽量保证NG零漏检；
        - balanced_best：训练集/测试集综合最优。
    """

    standard_id: str
    standard_name: str
    model_file_name: str
    ng_weight: float
    threshold: float


# 当前文件自己的默认标准：NG全部检出。
# 这组参数不是脚本里临时拍脑袋定的，而是来自前面的训练集/测试集评估：
#   训练集 NG漏检=0，测试集 NG漏检=0；
#   全部样本 OK过杀=35/113，大约三成OK会被打成NG。
ZERO_NG_CONFIG = InferenceConfig(
    standard_id="ng_zero_miss",
    standard_name="NG全部检出标准：训练集确定NG漏检=0，尽量减少OK过杀",
    model_file_name="推理模型_NG全部检出_当前划分.joblib",
    ng_weight=8.0,
    threshold=-0.02538463467964203,
)


def load_module(module_name: str, path: Path):
    """按文件路径动态导入一个 Python 模块。

    为什么不用普通 import：
        这个项目里有些脚本文件名包含中文，而且不一定在 Python 包结构里；
        用 importlib.util.spec_from_file_location 可以直接按绝对路径加载，
        不要求目录里有 __init__.py。
    """

    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"Cannot import {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    spec.loader.exec_module(module)
    return module


def load_dependencies() -> tuple[Any, Any, Any]:
    """加载推理必须复用的本地模块。

    返回三个对象：
        1. m53：
           来自前面的 SVM 搜索脚本，里面有读取特征CSV、构建正反转矩阵、
           以及按基础特征名映射到模型列号的函数。
        2. tdms_reader：
           来自 train_所有电机_tdms_ch1_ok_ng_svm.py，
           主要用 read_tdms_ch1()，保证推理时 ch1 读取规则和训练时一致。
        3. audio_ind：
           audio_indicator_functions.py，训练和推理都用同一个
           extract_all_indicators()，避免特征口径不一致。
    """

    sys.path.insert(0, str(DEPS_DIR))
    sys.path.insert(0, str(PACKAGE_ROOT))
    svm_search = load_module("pair_svm_search_for_infer", DEPS_DIR / "run_all_motors_ch1_pair_features_svm_weight_threshold_search.py")
    tdms_reader = load_module("tdms_ch1_reader_for_infer", DEPS_DIR / "train_所有电机_tdms_ch1_ok_ng_svm.py")
    audio_ind = load_module("audio_indicator_functions_for_infer", PACKAGE_ROOT / "audio_indicator_functions.py")
    return svm_search.m53, tdms_reader, audio_ind


def make_model(ng_weight: float) -> Pipeline:
    """创建和训练阶段一致的 SVM Pipeline。

    Pipeline 的三步：
        1. SimpleImputer(strategy="median")
           如果某些特征出现 NaN，用训练集的中位数补齐。
        2. RobustScaler()
           用鲁棒缩放处理特征量纲差异，对极端值比 StandardScaler 更不敏感。
        3. SVC(...)
           RBF核SVM；OK权重固定1.0，NG权重由不同推理标准决定。

    注意：
        这里只是创建模型结构，真正 fit() 在 build_model_artifact() 里完成。
    """

    return Pipeline(
        [
            ("imputer", SimpleImputer(strategy="median")),
            ("scaler", RobustScaler()),
            (
                "svm",
                SVC(
                    kernel="rbf",
                    C=3.0,
                    gamma="scale",
                    class_weight={0: 1.0, 1: float(ng_weight)},
                ),
            ),
        ]
    )


def pred_from_scores(scores: np.ndarray, threshold: float) -> np.ndarray:
    """把 SVM 分数转成 0/1 类别。

    SVC.decision_function() 的分数越大，越靠近类别1，也就是 NG。
    因此：
        score > threshold  -> NG
        score <= threshold -> OK
    """

    return (scores > threshold).astype(np.int64)


def eval_pred(y: np.ndarray, pred: np.ndarray) -> dict[str, Any]:
    """计算验证指标，便于确认模型和前面搜索结果一致。

    confusion_matrix(labels=[0, 1]) 返回顺序是：
        [[真OK判OK, 真OK判NG],
         [真NG判OK, 真NG判NG]]

    其中：
        OK过杀 = 真OK判NG；
        NG漏检 = 真NG判OK。
    """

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


def load_selected_features(source_model_file: Path) -> tuple[list[str], list[str], list[int]]:
    """从原始训练模型中读取最终选中的特征。

    原始模型文件里保存了：
        selected_base_features：最终选中的基础指标名，例如 band_900_950_mean；
        base_features：训练特征表里所有基础指标的顺序；
        selected_columns：基础指标展开成正转/反转后的模型输入列号。

    推理必须使用同一批特征、同一列顺序，否则分数会错。
    """

    if not source_model_file.exists():
        raise FileNotFoundError(f"缺少已选特征来源模型: {source_model_file}")
    payload = joblib.load(source_model_file)
    selected_base = list(payload["selected_base_features"])
    base_features = list(payload["base_features"])
    selected_cols = list(payload["selected_columns"])
    return selected_base, base_features, selected_cols


def build_model_artifact(
    config: InferenceConfig,
    feature_csv: Path,
    source_model_file: Path,
    model_file: Path,
    force: bool = False,
) -> dict[str, Any]:
    """构建或读取当前推理标准对应的模型包。

    为什么这里会“重新训练”一个推理模型：
        前面搜索出的通用模型文件保存的是某一组默认参数；
        但现在两个推理脚本需要使用不同 NG 权重和不同阈值。
        所以这里用同一份训练特征、同一批已选特征，按当前配置重新 fit SVM，
        然后保存成当前标准自己的 joblib 文件。

    缓存逻辑：
        如果 model_file 已存在，并且没有加 --rebuild-model，
        就直接读取缓存模型，推理会更快；
        如果加了 --rebuild-model，就重新从 FEATURE_CSV 训练并覆盖缓存。

    artifact 里不仅保存模型，还保存验证指标、特征列、阈值、模型参数。
    这样脚本每次运行都能打印“模型验证”，方便发现模型文件是否错了。
    """

    if model_file.exists() and not force:
        return joblib.load(model_file)

    m53, _, _ = load_dependencies()
    selected_base, _, _ = load_selected_features(source_model_file)
    rows = m53.read_csv_rows(feature_csv.resolve())
    X, y, base_features, column_names, sample_ids, labels = m53.build_pair_matrix(rows)
    X = m53.fill_finite(X)
    selected_cols = m53.pair_indices(base_features, selected_base)

    train_idx, test_idx = train_test_split(
        np.arange(y.size),
        test_size=0.20,
        random_state=20260601,
        stratify=y,
    )
    model = make_model(config.ng_weight)
    model.fit(X[train_idx][:, selected_cols], y[train_idx])

    train_scores = model.decision_function(X[train_idx][:, selected_cols])
    test_scores = model.decision_function(X[test_idx][:, selected_cols])
    all_scores = model.decision_function(X[:, selected_cols])
    verification = {
        "训练集": eval_pred(y[train_idx], pred_from_scores(train_scores, config.threshold)),
        "测试集": eval_pred(y[test_idx], pred_from_scores(test_scores, config.threshold)),
        "全部样本": eval_pred(y, pred_from_scores(all_scores, config.threshold)),
    }

    artifact = {
        "model": model,
        "standard_id": config.standard_id,
        "standard_name": config.standard_name,
        "model_params": {
            "kernel": "rbf",
            "C": 3.0,
            "gamma": "scale",
            "OK_weight": 1.0,
            "NG_weight": config.ng_weight,
        },
        "threshold": config.threshold,
        "selected_base_features": selected_base,
        "base_features": base_features,
        "selected_columns": selected_cols,
        "column_names": column_names,
        "feature_csv": str(feature_csv.resolve()),
        "source_model_file": str(source_model_file.resolve()),
        "train_test_split": {
            "test_size": 0.20,
            "random_state": 20260601,
            "train_samples": int(train_idx.size),
            "test_samples": int(test_idx.size),
        },
        "verification": verification,
        "sample_ids": sample_ids,
        "labels": labels,
        "label_rule": "filename contains OK/NG; inference itself does not use file name labels",
        "channel_rule": "TDMS ch1 only",
        "direction_rule": "first input is forward; second input is reverse",
    }
    model_file.parent.mkdir(parents=True, exist_ok=True)
    joblib.dump(artifact, model_file)
    return artifact


def extract_features_from_tdms(tdms_path: Path, default_sample_rate: float | None) -> tuple[dict[str, float], dict[str, Any]]:
    """读取单个 TDMS 的 ch1，并提取 audio_indicator 全部指标。

    重要约束：
        这里只调用 read_tdms_ch1()，不会读取 ch2/ch3/ch4 等其它通道；
        如果 TDMS 里没有采样率属性，可以通过 --default-sample-rate 手动指定；
        返回的 info 只用于打印和保存，不参与模型判断。
    """

    _, tdms_reader, audio_ind = load_dependencies()
    values, sample_rate, group_name, channel_name = tdms_reader.read_tdms_ch1(tdms_path.resolve(), default_sample_rate)
    features = audio_ind.extract_all_indicators(values, sample_rate)
    info = {
        "TDMS": str(tdms_path.resolve()),
        "采样率": int(sample_rate),
        "点数": int(values.size),
        "时长秒": float(values.size / sample_rate),
        "group": group_name,
        "channel": channel_name,
    }
    return features, info


def build_pair_row(
    forward_tdms: Path,
    reverse_tdms: Path,
    base_features: list[str],
    default_sample_rate: float | None,
) -> tuple[np.ndarray, dict[str, Any], dict[str, Any]]:
    """把正转和反转两个 TDMS 组装成一行模型输入。

    训练时的格式是“一个电机样本一行”：
        正转_某指标, 反转_某指标

    所以推理时必须也把两个 TDMS 当成同一个电机样本来处理。
    这里严格按 base_features 的训练顺序拼列：
        feature1 的正转值、feature1 的反转值、
        feature2 的正转值、feature2 的反转值……
    """

    forward_features, forward_info = extract_features_from_tdms(forward_tdms, default_sample_rate)
    reverse_features, reverse_info = extract_features_from_tdms(reverse_tdms, default_sample_rate)

    missing = [
        feature
        for feature in base_features
        if feature not in forward_features or feature not in reverse_features
    ]
    if missing:
        preview = ", ".join(missing[:10])
        raise RuntimeError(f"特征缺失 {len(missing)} 个，前几个: {preview}")

    values: list[float] = []
    for feature in base_features:
        values.append(float(forward_features[feature]))
        values.append(float(reverse_features[feature]))
    return np.array([values], dtype=np.float64), forward_info, reverse_info


def infer_pair(
    forward_tdms: Path,
    reverse_tdms: Path,
    artifact: dict[str, Any],
    default_sample_rate: float | None = None,
) -> dict[str, Any]:
    """对一对正转/反转 TDMS 做最终 OK/NG 推理。

    这里不会使用文件名里的 OK/NG，也不会读取真实标签。
    判断只来自：
        ch1信号 -> audio_indicator特征 -> SVM分数 -> 固定阈值。
    """

    X, forward_info, reverse_info = build_pair_row(
        forward_tdms,
        reverse_tdms,
        list(artifact["base_features"]),
        default_sample_rate,
    )
    selected_cols = list(artifact["selected_columns"])
    threshold = float(artifact["threshold"])
    score = float(artifact["model"].decision_function(X[:, selected_cols])[0])
    pred_id = int(score > threshold)
    return {
        "推理结果": ID_TO_LABEL[pred_id],
        "SVM分数": score,
        "判定阈值": threshold,
        "标准": artifact["standard_name"],
        "模型参数": artifact["model_params"],
        "正转TDMS信息": forward_info,
        "反转TDMS信息": reverse_info,
    }


def write_result_csv(path: Path, result: dict[str, Any]) -> None:
    """把单次推理结果保存成 CSV。

    只有用户传入 --output-csv 时才会保存。
    CSV 里包含：
        推理结果、SVM分数、阈值、模型参数、正反转文件路径、采样率、点数、通道名。
    """

    row = {
        "推理结果": result["推理结果"],
        "SVM分数": result["SVM分数"],
        "判定阈值": result["判定阈值"],
        "标准": result["标准"],
        "SVM核函数": result["模型参数"]["kernel"],
        "C": result["模型参数"]["C"],
        "gamma": result["模型参数"]["gamma"],
        "OK权重": result["模型参数"]["OK_weight"],
        "NG权重": result["模型参数"]["NG_weight"],
        "正转TDMS": result["正转TDMS信息"]["TDMS"],
        "反转TDMS": result["反转TDMS信息"]["TDMS"],
        "正转采样率": result["正转TDMS信息"]["采样率"],
        "反转采样率": result["反转TDMS信息"]["采样率"],
        "正转点数": result["正转TDMS信息"]["点数"],
        "反转点数": result["反转TDMS信息"]["点数"],
        "正转channel": result["正转TDMS信息"]["channel"],
        "反转channel": result["反转TDMS信息"]["channel"],
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8-sig", newline="") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(row))
        writer.writeheader()
        writer.writerow(row)


def print_result(result: dict[str, Any], artifact: dict[str, Any], model_file: Path) -> None:
    """把推理结果和模型验证指标打印到命令行。

    打印“模型验证”的目的：
        让你每次运行脚本时都能看到这份模型在训练集/测试集上的表现，
        比如 NG零漏检脚本应该显示训练集和测试集 NG漏检都等于0。
    """

    print(f"推理结果: {result['推理结果']}")
    print(f"SVM分数: {result['SVM分数']:.12g}")
    print(f"判定阈值: {result['判定阈值']:.12g}")
    print(f"标准: {result['标准']}")
    print(
        "模型参数: "
        f"kernel={result['模型参数']['kernel']}, "
        f"C={result['模型参数']['C']}, "
        f"gamma={result['模型参数']['gamma']}, "
        f"OK权重={result['模型参数']['OK_weight']}, "
        f"NG权重={result['模型参数']['NG_weight']}"
    )
    print(f"模型文件: {model_file}")
    print(f"正转ch1: {result['正转TDMS信息']['channel']}, 点数={result['正转TDMS信息']['点数']}, 采样率={result['正转TDMS信息']['采样率']}")
    print(f"反转ch1: {result['反转TDMS信息']['channel']}, 点数={result['反转TDMS信息']['点数']}, 采样率={result['反转TDMS信息']['采样率']}")
    if "verification" in artifact:
        print("模型验证:")
        for name in ["训练集", "测试集", "全部样本"]:
            metric = artifact["verification"][name]
            print(
                f"  {name}: 准确率={metric['准确率']:.4f}, "
                f"OK过杀={metric['OK过杀数']}, NG漏检={metric['NG漏检数']}, "
                f"矩阵OK->OK/NG={metric['真OK判OK']}/{metric['真OK判NG']}, "
                f"NG->OK/NG={metric['真NG判OK']}/{metric['真NG判NG']}"
            )


def parse_args(config: InferenceConfig) -> argparse.Namespace:
    """定义命令行参数。

    最常用的方式：
        python 脚本.py "正转.tdms" "反转.tdms"

    可选参数：
        --rebuild-model：
            强制重新训练当前标准的推理模型；
        --output-csv：
            保存单次推理结果；
        --default-sample-rate：
            TDMS缺少采样率属性时手动指定采样率，例如 51200。
    """

    parser = argparse.ArgumentParser(description=config.standard_name)
    parser.add_argument("forward_tdms", type=Path, help="正转TDMS文件路径，只取ch1")
    parser.add_argument("reverse_tdms", type=Path, help="反转TDMS文件路径，只取ch1")
    parser.add_argument("--default-sample-rate", type=float, default=None, help="TDMS缺少采样率属性时使用")
    parser.add_argument("--feature-csv", type=Path, default=FEATURE_CSV, help="训练用的电机级正反转特征CSV")
    parser.add_argument("--source-model-file", type=Path, default=SOURCE_MODEL_FILE, help="用于读取已选特征的模型文件")
    parser.add_argument("--model-file", type=Path, default=RESULT_DIR / config.model_file_name, help="本标准的推理模型文件")
    parser.add_argument("--rebuild-model", action="store_true", help="重新从特征CSV训练并覆盖推理模型")
    parser.add_argument("--output-csv", type=Path, default=None, help="可选：把单次推理结果保存为CSV")
    return parser.parse_args()


def main(config: InferenceConfig = ZERO_NG_CONFIG) -> int:
    """脚本主入口。

    运行顺序：
        1. 解析命令行参数；
        2. 读取或重建当前标准对应的模型；
        3. 读取正转/反转TDMS并推理；
        4. 打印结果；
        5. 如果指定 --output-csv，就保存CSV。
    """

    args = parse_args(config)
    artifact = build_model_artifact(
        config=config,
        feature_csv=args.feature_csv,
        source_model_file=args.source_model_file,
        model_file=args.model_file,
        force=args.rebuild_model,
    )
    result = infer_pair(
        forward_tdms=args.forward_tdms,
        reverse_tdms=args.reverse_tdms,
        artifact=artifact,
        default_sample_rate=args.default_sample_rate,
    )
    print_result(result, artifact, args.model_file)
    if args.output_csv is not None:
        write_result_csv(args.output_csv, result)
        print(f"结果CSV: {args.output_csv.resolve()}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
