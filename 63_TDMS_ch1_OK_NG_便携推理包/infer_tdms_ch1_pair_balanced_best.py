#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""输入正转/反转两个 TDMS 文件，使用 ch1 做 OK/NG 推理。

这个脚本对应“综合最优”标准：
    - 不是追求 NG 零漏检；
    - 而是综合训练集和测试集一起看；
    - 目标是在测试集准确率、OK召回、NG召回之间取得更平衡的结果；
    - 当前固定参数来自前面 tradeoff 表的综合排序：
        SVM核函数 = rbf
        C = 3.0
        gamma = scale
        OK权重 = 1.0
        NG权重 = 2.0
        判定阈值 = 0.5

为什么这个脚本很短：
    两个推理标准的流程完全一样：
        读取正转TDMS ch1；
        读取反转TDMS ch1；
        提取 audio_indicator 特征；
        按训练时的特征顺序拼成一行；
        用 SVM 分数和阈值判 OK/NG。

    因此具体实现都复用 infer_tdms_ch1_pair_ng_zero_miss.py。
    本文件只负责定义“综合最优”这组参数，然后调用公共 main()。

输入约定：
    第 1 个位置参数必须是“正转”TDMS；
    第 2 个位置参数必须是“反转”TDMS；
    推理过程只取 ch1，不看其它通道；
    推理过程不使用文件名里的 OK/NG 标签。

依赖说明：
    依赖和 infer_tdms_ch1_pair_ng_zero_miss.py 完全一样：
    numpy、scipy、scikit-learn、joblib、nptdms、soundfile，
    以及间接导入的 matplotlib、openpyxl，
    以及本项目里的训练/读取/特征脚本。
"""

from __future__ import annotations

import importlib.util
import sys
from pathlib import Path


# 当前脚本所在目录，也就是“分析脚本与结果/01_脚本”。
SCRIPT_DIR = Path(__file__).resolve().parent

# 公共实现脚本。
# 注意：虽然文件名里带 ng_zero_miss，但里面的大部分函数是通用的：
#   - 加载依赖；
#   - 读取TDMS ch1；
#   - 提取特征；
#   - 训练/缓存推理模型；
#   - 执行推理并打印结果。
# 本文件只复用这些公共函数，并换成综合最优配置。
COMMON_SCRIPT = SCRIPT_DIR / "infer_tdms_ch1_pair_ng_zero_miss.py"

# 按路径导入公共脚本。
# 这里不用普通 import，是因为脚本目录不是标准 Python 包；
# 用 importlib.util.spec_from_file_location 可以稳定按文件路径加载。
spec = importlib.util.spec_from_file_location("tdms_pair_infer_common", COMMON_SCRIPT)
if spec is None or spec.loader is None:
    raise RuntimeError(f"Cannot import {COMMON_SCRIPT}")
common = importlib.util.module_from_spec(spec)
sys.modules["tdms_pair_infer_common"] = common
spec.loader.exec_module(common)


# 综合最优标准的固定配置。
# 和 NG零漏检标准相比：
#   - NG权重从 8.0 降到 2.0，模型不会那么激进地判 NG；
#   - 阈值从 -0.025... 提到 0.5，OK过杀明显减少；
#   - 测试集准确率约 93.88%，测试集OK过杀=1，NG漏检=2。
BALANCED_BEST_CONFIG = common.InferenceConfig(
    standard_id="balanced_best",
    standard_name="综合最优标准：训练集和测试集一起看，测试集准确率93.88%，NG漏检不增加且OK过杀更少",
    model_file_name="推理模型_综合最优_当前划分.joblib",
    ng_weight=2.0,
    threshold=0.5,
)


if __name__ == "__main__":
    # 调用公共脚本里的 main()，但传入综合最优配置。
    # 所以命令行参数、输出CSV、模型重建逻辑都和第一个脚本一致。
    raise SystemExit(common.main(BALANCED_BEST_CONFIG))
