# V54 修改与验证记录

## 交付
- 最终版本：20260905_180510_v54_双向波形与突变异音检测
- 程序：E:\李\公司安排\捷和电机\publish\20260905_180510_v54_双向波形与突变异音检测\BRCDAQdemo.Avalonia.exe
- 这是已有项目，沿用现有目录，无目录迁移。
- 180252 同名 V54 文件夹为本次较早的构建，正式交付使用 180510 版本。

## 业务变化
1. 固定矩阵时频图界面、预热调用、采集后生成调用停用，发布时不复制旧图像组件。
2. 突变异音检测继续使用用户指定 best_epoch_weights.pth，匹配的自归一化预处理不变。
3. 界面移除网络架构、计算设备等展示；结果卡改为突变异音检测。
4. 正转、反转波形独立绘制，均从左向右逐步增长，完成后保留，下次有效启动采集时清空。
5. 停用异音规则评估、拦截与绘图。采集质量检查（无有效数据、未启动、直流偏移等）保留。
6. 显示分数改为异常指数；提示为“越高：异常越显著；越低：运行越稳定。”
7. 正常日志采用业务名称。原始组件输出不直接显示，缺失依赖、环境版本不匹配、运行库加载失败等转换为中文说明。
8. 突变异音状态卡使用等待生成、OK、NG。失败、取消、采集无效时保持等待生成，方向栏明确说明原因，避免伪造OK。
9. 独立检测结果表改称“突变异音检测结果.xlsx”，图片放在“突变异音检测”目录。
10. 原异常指数模型、模型选择、特征、数值、分级、音频振幅处理、运动控制流程没有改变。

## 指定模型
- 源权重：E:\PyCharmMiscProject\NI模型训练\logs\20260905_121208_R101_训练集V2_200轮\resume_148_to_200\weights\best_epoch_weights.pth
- SHA256：6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227
- 权重文件锁定和启动校验继续有效；模型不匹配时明确失败，不回退旧权重。
- 原异常指数推理包与V51逐文件哈希一致。
- 内部模型路径与校验信息仍保留在结果文件中用于追溯；本次主要隐藏界面和正常日志中的算法术语。

## 修改文件
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs：采集块带方向、启动清图、停用旧流程、日志统一出口。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.Detr.cs：检测状态和业务名称。
- BRCDAQdemo.Core/DetrInferenceClient.cs：启动、预热及错误消息名称。
- BRCDAQdemo.Core/BusinessLogFormatter.cs：业务日志转换。
- BRCDAQdemo.Avalonia/Views/ScopeWindow.axaml：采集界面双向波形、检测图、结果卡、提示。
- BRCDAQdemo.Avalonia/Views/ScopeWindow.axaml.cs：分方向绘图及清空。
- tools/DetrR101/detr_r101_service.py：输出目录之外的表格名称与模型展示名；计算未改。
- tools/publish_detr_r101.ps1：独立V54发布、不带旧固定矩阵组件、发布说明。
- tools/DetrCheck/Program.cs：模型回归、完整采集分析调用、质量拦截及日志测试。
- tools/AcquisitionUiCheck/：无硬件模拟绘图、分辨率截图和状态保留验证。
- tools/DetrR101/SmokeWindow.ps1：正式exe离线启动及业务日志检查。

## 验证结果
- 主程序编译成功，0警告、0错误。
- 指定权重C#调用与之前源码参考输出一致；同一样本的检测置信度误差在1e-4以内。
- 异常指数测试样本仍为 -1.7381984625143145，与旧版本一致。
- 用真实TDMS路径走完整采集后分析入口，两种模型均成功；不启动固定矩阵进程。
- 无效采集仍会跳过模型并保留质量异常说明。
- 修改模型文件后会被拒绝，且不会破坏异常指数结果。
- 渐进波形测试通过：已采集时段逐步增长、反转不覆盖正转、下一次清空两图。
- UI布局在1600x900和1360x720约束下截图检查通过。
- UI测试的时域波形为模拟信号，检测图为已有真实样本结果，不等同硬件实采验收。
- 正式exe以 --offline 启动成功，窗口响应正常，两种模型预热完成，无自动连接或真实输出行为。
- 正式启动日志仅包含：
  - 突变异音检测模型正在载入并预热。
  - 异常指数模型预热完毕。
  - 突变异音检测模型预热完毕。
- 发布器检查无 .py / .cs / .pdb / .h 文件。字节码/.NET程序不保证无法反编译。
- 未进行真实运动机构和采集卡试运行。

## 开发验证产物
- build/ui_v54/checks.txt
- build/ui_v54/reverse_progress.png
- build/ui_v54/completed_1600.png
- build/ui_v54/completed_1360.png
- build/ui_v54/cleared.png
- build/smoke_v54_final/startup.log
- build/smoke_v54_final/startup.png
