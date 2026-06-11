# TDMS ch1 正反转六段阈值推理包

这个文件夹可以整体复制给别人使用。输入一个电机样本的两个 TDMS 文件，脚本只读取 ch1，提取正转/反转特征，加载包内 SVM 模型，输出 6 段分类。

## 六段分类

SVM 分数越大越像 NG，越小越像 OK。

| SVM分数范围 | 输出 |
|---|---|
| `score <= -1.0` | `1_高置信OK` |
| `-1.0 < score <= -0.5` | `2_倾向OK` |
| `-0.5 < score <= 0.15` | `3_弱倾向OK` |
| `0.15 < score <= 0.87` | `4_弱倾向NG` |
| `0.87 < score <= 1.5` | `5_倾向NG` |
| `score > 1.5` | `6_高置信NG` |

## 安装依赖

如果对方电脑已经有这些 Python 包，可以直接运行。否则先运行：

```powershell
.\install_dependencies_to_vendor.bat
```

这个 bat 会把第三方依赖安装到本文件夹的 `vendor` 目录里。脚本启动时会优先从 `vendor` 读取依赖。

要求：建议 64 位 Python 3.12。

## 推理命令

```powershell
python .\infer_tdms_ch1_pair_six_band.py "D:\path\正转.tdms" "D:\path\反转.tdms"
```

保存 CSV：

```powershell
python .\infer_tdms_ch1_pair_six_band.py "D:\path\正转.tdms" "D:\path\反转.tdms" --output-csv ".\outputs\result.csv"
```

默认会根据文件名里的 `正转` / `反转` 自动确认顺序；如果文件名没有方向信息，就按第 1 个正转、第 2 个反转处理。

如果 TDMS 缺少采样率属性，可以加：

```powershell
--default-sample-rate 51200
```

## 示例

运行 OK 示例：

```powershell
.\run_example_OK.bat
```

运行 NG 示例：

```powershell
.\run_example_NG.bat
```

## 文件说明

- `infer_tdms_ch1_pair_six_band.py`：主推理脚本。
- `models/`：训练好的 SVM 模型。
- `audio_indicator_functions.py`：训练/推理一致的特征提取函数。
- `deps/tdms_to_wav.py`：TDMS 兼容读取依赖，包含字节序修正逻辑。
- `data/`：模型参数、选中特征、六段阈值验证汇总。
- `example_tdms/`：用于验证脚本能跑通的 OK/NG 示例。
- `requirements.txt`：第三方 Python 依赖。
- `vendor/`：可选，本地安装依赖目录。
