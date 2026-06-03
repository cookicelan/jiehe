# TDMS ch1 正反转 OK/NG + top8特征箱线图便携包

这个文件夹可以整体复制给别人使用。它包含两个功能：

1. 输入正转/反转两个 TDMS，输出 OK/NG 推理结果；
2. 输入正转/反转两个 TDMS，生成 top8 区分特征箱线图，并把这个电机样本的大圆点叠加到训练集 OK/NG 分布上。

输入两个 TDMS 文件时：

- 第 1 个参数：正转 TDMS
- 第 2 个参数：反转 TDMS

脚本只读取 TDMS 的 `ch1`，不会看其它通道，也不会用文件名里的 `OK/NG` 标签参与判断。

## 1. 安装依赖

进入本文件夹后执行：

```powershell
pip install -r requirements.txt
```

如果对方使用 conda，也可以先创建环境：

```powershell
conda create -n motor_tdms_infer python=3.11
conda activate motor_tdms_infer
pip install -r requirements.txt
```

## 2. 综合最优脚本

这个脚本更适合正常筛选，训练集和测试集综合表现最好：

- OK权重 = 1.0
- NG权重 = 2.0
- 判定阈值 = 0.5
- 测试集准确率约 93.88%

运行：

```powershell
python .\infer_tdms_ch1_pair_balanced_best.py "D:\path\正转.tdms" "D:\path\反转.tdms"
```

保存CSV结果：

```powershell
python .\infer_tdms_ch1_pair_balanced_best.py "D:\path\正转.tdms" "D:\path\反转.tdms" --output-csv ".\推理结果_综合最优.csv"
```

## 3. top8特征箱线图定位脚本

这个脚本会读取训练集缓存特征，取 OK/NG 区分度最好的 8 个基础指标，生成 4行2列 的箱线图。

每张子图里会显示：

- 训练集 OK 正转分布
- 训练集 NG 正转分布
- 训练集 OK 反转分布
- 训练集 NG 反转分布
- 当前输入样本的正转特征值大圆点
- 当前输入样本的反转特征值大圆点

运行示例：

```powershell
python .\plot_tdms_ch1_top8_feature_boxplots.py ".\example_tdms\NG105_正转.tdms" ".\example_tdms\NG105_反转.tdms"
```

输出会保存到 `outputs/`：

- `*_top8特征箱线图定位.png`
- `*_top8输入样本特征值.csv`
- `*_top8使用特征列表.csv`

## 4. NG全部检出脚本

这个脚本更激进，目标是尽量保证 NG 不漏检：

- OK权重 = 1.0
- NG权重 = 8.0
- 判定阈值 = -0.02538463467964203
- 当前验证里训练集和测试集 NG漏检都为 0
- 代价是 OK过杀会明显增加

运行：

```powershell
python .\infer_tdms_ch1_pair_ng_zero_miss.py "D:\path\正转.tdms" "D:\path\反转.tdms"
```

保存CSV结果：

```powershell
python .\infer_tdms_ch1_pair_ng_zero_miss.py "D:\path\正转.tdms" "D:\path\反转.tdms" --output-csv ".\推理结果_NG全部检出.csv"
```

## 5. 推理输出怎么看

脚本会打印：

- `推理结果`：最终 OK 或 NG
- `SVM分数`：模型分数，分数越大越像 NG
- `判定阈值`：分数大于阈值判 NG，否则判 OK
- `正转ch1/反转ch1`：确认实际读取的通道、点数、采样率
- `模型验证`：当前模型在训练集/测试集/全部样本上的历史验证指标

## 6. 文件夹内容

- `infer_tdms_ch1_pair_balanced_best.py`：综合最优推理入口
- `infer_tdms_ch1_pair_ng_zero_miss.py`：NG全部检出推理入口
- `plot_tdms_ch1_top8_feature_boxplots.py`：top8特征箱线图定位入口
- `audio_indicator_functions.py`：训练和推理一致的特征提取函数
- `models/`：已训练好的模型文件
- `data/`：训练特征CSV、训练集划分CSV、训练集特征区分度排序CSV
- `deps/`：推理时会导入的本地辅助脚本
- `example_tdms/`：已复制进来的 NG105 正转/反转示例TDMS
- `outputs/`：脚本默认输出目录
- `requirements.txt`：Python依赖清单

## 7. 注意事项

- 正转和反转不要传反；传反会导致特征列顺序错。
- top8箱线图脚本会根据文件名里的“正转/反转”自动识别方向。
- 如果 TDMS 里没有采样率属性，可以加 `--default-sample-rate 51200`。
- 如果只想推理，不需要加 `--rebuild-model`。
- 只有确认训练CSV和模型文件都在本包里时，才使用 `--rebuild-model`。
