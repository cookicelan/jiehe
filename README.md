# 捷和电机检测上位机

这是已有的 Avalonia/.NET 桌面项目，保留现有目录结构。当前源码对应 V65 功能：BRC采集、运动控制、异常指数与DETR双模型检测、实时听音、低负载波形、推理结果合表。

## 当前功能

- ch1振动采集，每方向51,200 Hz、3秒；正转和反转分别保存TDMS及波形。
- 波形每通道最多2048点，以分段峰值包络保留尖峰和原始时间坐标，每秒刷新一次；可关闭实时波形并在采集后显示。该开关不减少采集、保存、推理或音频数据。
- ECI2A18B运动控制、传感器稳定检查、采集结束复位、失败和取消清理。
- 异常指数检测保留六段分类；DETR采用ResNet101续训权重，有效NG框置信度严格大于0.4时保留。
- DETR时频图为599×257 RGB，Hann窗512点、步长256点、完整窗口、逐频率时间中位数自归一化、jet上限5，高频在上。模型前执行RGB /255及ImageNet均值/标准差标准化。
- 实时听音默认开启、30%音量，只在正反转实际采集时播放ch1振动信号；采集结束或取消自动静音。历史TDMS可手动回放。
- 推理结果追加到同一工作表，保留异常指数六段判定、突变异音正反转结果、总判定和人工复判；12列、斑马纹，不输出突变异音置信度列。
- 同次电机采集的正反转检测图片存放在同一个电机文件夹。
- 提供可选采集诊断。代码与检查不代表客户现场UU远程卡顿已经解决。

## 目录

- `BRCDAQdemo.Avalonia/`：界面、波形绘制、资源及运动控制运行库。
- `BRCDAQdemo.Core/`：采集SDK封装、业务流程、运动控制、音频、模型通信和结果表。
- `tools/`：推理服务源码、原生组件构建、版本发布和专项检查工具。
- `docs/`：I/O说明、历史版本修改与验证记录、音频库许可证。历史文档中的旧行为以文档对应版本为准。

## 编译与离线检查

Windows x64，.NET SDK 10。项目从NuGet还原Avalonia、ScottPlot、NAudio等依赖。

```powershell
dotnet build BRCDAQdemo.Avalonia/BRCDAQdemo.Avalonia.csproj -c Release -p:Platform=x64 -p:DisableDetrForComparison=false
dotnet run --project BRCDAQdemo.Avalonia/BRCDAQdemo.Avalonia.csproj -c Release -p:Platform=x64 -- --offline
```

`--offline`用于窗口/模型启动检查，不连接硬件。普通启动沿用自动连接流程，连接真实设备前请确认现场机械状态与I/O配置。

`DisableDetrForComparison=true`构建停用DETR预热和推理的对照版；正常构建使用false。V62/V63历史发布为停用对照版，V64恢复双模型并保留实时听音。

## 外部运行依赖

仓库不包含训练权重、采集数据、客户settings.xml、已发布exe或完整Python运行环境。

正式运行还需要配套的64位Python3.10及模型依赖，以及以下运行目录：

- `AnomalyModel/`：异常指数原生运行组件及`models/model.joblib`。
- `ImpactModel/`：DETR原生运行组件及`models/model.pth`（启用DETR时需要）。
- `TrainingRuntime/`：训练/校验原生运行组件及配套模型。

当前DETR权重SHA-256：`6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227`。这是原训练的续训best权重；仅改文件名不会改变模型。

BRC SDK运行DLL已在原仓库中；运动控制依赖`BRCDAQdemo.Avalonia/MotionSdk/zauxdll.dll`和`zmotion.dll`。供应商运行库应按其授权使用。

## 发布与检查

`tools/PublishLowLoadWaveform.ps1 -Dotnet <dotnet.exe路径> [-Baseline <完整V64发布目录>]`生成V65并校验复用的模型及运行依赖；`tools/PublishConfidence.ps1`记录V64发布流程；`tools/NativeRuntime/build_native.py`构建模型原生组件。当前这些工具仍依赖开发机历史发布包、训练工程及模型源码，不能仅凭新克隆的仓库完整重建所有模型组件；需准备外部资源并调整路径。

每次正式发布应放在项目上级`publish/日期时间_版本_说明/`的新目录，保留README、变更记录和所有运行依赖，不覆盖历史版本。

专项检查包括`tools/LiveAudioCheck/`、`tools/LiveAudioUiCheck/`、`tools/ResultWorkbookCheck/`、`tools/DetrCheck/`等。部分历史检查依赖本地TDMS、原模型包和既有检查产物；不是无需数据即可运行的统一测试套件。最近版本的具体验证范围见`docs/v63_live_audio_validation.md`与`docs/v64_confidence.md`。

## Git收录范围

提交源码、项目配置、界面资源、必要SDK运行库、构建/检查脚本和开发文档。忽略build、bin、obj、publish、日志、现场配置、模型权重、原始数据、推理输出和Python依赖缓存。
