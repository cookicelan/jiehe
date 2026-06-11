# TDMS ch1 正反转成对 SVM 六段推理包

## 安装依赖

双击 `install_requirements.bat`，或在命令行执行：

```bat
pip install -r requirements.txt
```

## 推理一个电机样本

输入两个 TDMS 文件，一个正转、一个反转。脚本会根据文件名中的 `正转` / `反转` 自动识别；识别不到时，按第一个为正转、第二个为反转。

```bat
python infer_tdms_ch1_pair_six_band.py 正转.tdms 反转.tdms --output-csv result.csv
```

如果 TDMS 缺少采样率属性，可加：

```bat
python infer_tdms_ch1_pair_six_band.py 正转.tdms 反转.tdms --default-sample-rate 51200 --output-csv result.csv
```

输出包括 SVM 分数、六段分类结果、目标标签 OK/NG、5 个阈值、正反转 TDMS 路径、ch1 通道名、采样率和点数。

## 六段阈值

- `SVM分数 <= -1.0`: `1_高置信OK`
- `-1.0 < SVM分数 <= -0.5`: `2_倾向OK`
- `-0.5 < SVM分数 <= 0.15`: `3_弱倾向OK`
- `0.15 < SVM分数 <= 0.87`: `4_弱倾向NG`
- `0.87 < SVM分数 <= 1.5`: `5_倾向NG`
- `SVM分数 > 1.5`: `6_高置信NG`
