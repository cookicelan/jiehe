# TDMS ch1 STFT RT-DETR 全流程推理

## 文件

- `tdms_ch1_stft_rtdetr_full_pipeline.py`: 主脚本。
- `tdms_to_wav.py`: TDMS 读取辅助依赖。
- `models/best.pt`: 最新 RT-DETR 模型权重。
- `requirements.txt`: Python 第三方依赖清单。
- `run_infer.bat`: Windows 一键推理入口。

## 安装依赖

```bat
install_deps.bat
```

如果使用已有 Python/conda 环境，也可以执行：

```bat
python -m pip install -r requirements.txt
```

## 运行

```bat
run_infer.bat "D:\path\your_file.tdms"
```

或者：

```bat
python tdms_ch1_stft_rtdetr_full_pipeline.py "D:\path\your_file.tdms"
```

## 输出

默认输出到 `outputs\TDMS文件名\`：

- `*_ch1_STFT_w512_h256_time_median_ratio_jet.png`: ch1 时频伪彩色图。
- `*_bbox.png`: 画出 bbox 的图片。
- `*_ch1_STFT_w512_h256_time_median_ratio_jet.json`: LabelMe 标注。
- `*_summary.json`: 推理摘要。

终端会打印：

```text
RESULT=NG
```

或：

```text
RESULT=OK
```

有至少 1 个 bbox 时返回 `NG`，没有 bbox 时返回 `OK`。

## 默认参数

- STFT 窗长: `512`
- hop: `256`
- 频率方向中位数归一化: 对 STFT 强度矩阵按时间轴求每个频率 bin 的中位数，再逐频率相除。
- cmap: `jet`
- 伪彩色显示封顶: `5`
- 检测置信度: `0.25`
- RT-DETR iou: `0.70`
- 包含式 NMS: `0.70`

可改参数示例：

```bat
python tdms_ch1_stft_rtdetr_full_pipeline.py "D:\path\your_file.tdms" --conf 0.30 --device cpu
```
