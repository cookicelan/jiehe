# TDMS ch1 正反转 SVM 六段分类推理包

## 1. 安装依赖

本文件夹不包含 Python 公共库。第一次使用前运行：

```bat
install_dependencies.bat
```

或手动执行：

```bat
python -m pip install -r requirements.txt
```

## 2. 推理命令

```bat
python infer_tdms_ch1_pair_six_band.py "正转.tdms" "反转.tdms" --output-csv outputs\result.csv --output-feature-csv outputs\features.csv
```

脚本会优先根据文件名里的“正转/反转”自动识别顺序。识别不到时，按输入顺序处理：第一个正转，第二个反转。

如果 TDMS 文件缺少采样率属性，可加：

```bat
--default-sample-rate 51200
```

## 3. 输出

控制台和 `--output-csv` 会输出：

- SVM 分数
- 二分类标签 OK/NG
- 六段分类结果
- 六段目标标签 OK/NG
- 使用的 5 个六段阈值
- 正转/反转 TDMS 路径
- 正转/反转 ch1 通道名
- 采样率和点数

`--output-feature-csv` 会输出最终入模 24 个基础特征的正转/反转特征值。

## 4. 文件说明

- `infer_tdms_ch1_pair_six_band.py`：主推理脚本
- `audio_indicator_functions.py`：训练和推理一致的 audio indicator 特征提取脚本
- `deps/tdms_to_wav.py`：TDMS 读取与采样率识别辅助脚本
- `models/tdms_ch1_pair_six_band_svm.joblib`：训练好的 SVM 模型
- `data/最终模型参数.csv`：最终模型参数
- `data/最终选中特征.csv`：最终入模 24 个基础特征
- `data/六段阈值_汇总.csv`：六段阈值统计
