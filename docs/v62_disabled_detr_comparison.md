# V62 停用DETR对照版与V50/V60采集差异

## 结论

现场反馈：开启UU时偶发点数推进缓慢，关闭后可能恢复；也可能连续4～5个电机正常。采集时曾观察约25% GPU，推理时约5%，卡顿时主程序CPU低。
这些现象不能直接证明DETR与UU争用GPU。它们支持继续检查阶段性等待、界面更新、驱动/显存状态、通信和调度，而非把问题判定为CPU算力不足。
V62只停用DETR加载、预热及推理，不改变采集/绘图路径，方便现场做单变量对照。

## 发布程序代码核对

不是用当前Git HEAD代替V50。读取发布exe中的.NET bundle清单、提取程序集，再使用ILSpy反编译比较方法。
V50构建exe与正式发布exe的SHA256一致：`2F4B76EFB3F624B505A3CDC92650071E06FC54FFF7F7709F6A0A074D026A874C`。
V60正式exe SHA256：`74A66A83B346078335AF696E449E6130308C38FCB002F511E41C63581322B9DA`。

V50/V60单文件包均含214个条目，212个内容哈希相同，只有BRCDAQdemo.Core.dll及BRCDAQdemo.Avalonia.dll不同。
此结论只针对exe内的bundle，不表示两版包外的Python模型组件相同，也不代表现场驱动、参数或硬件状态相同。

| 项目 | V50 | V60 |
|---|---|---|
| 目标点数 | 采样率×采集秒数 | 相同计算 |
| 单次读数 | GetChannelsData，2秒超时，后台Task.Run | 同一SDK调用及超时，外层加诊断计时，内部仍Task.Run |
| 波形更新间隔 | 约500毫秒 | 约500毫秒 |
| 采集循环与界面 | await Renderer.Render | 仍等待该方法返回 |
| 波形展示 | 正反转复用WavePlot | 根据方向更新WavePlot或ReverseWavePlot，保留双向图 |
| 显示降采样 | 每通道约20000显示点目标 | 算法相同 |
| 启动后台服务 | 异常指数服务、001 OK固定矩阵时频图服务 | 异常指数服务、DETR服务 |
| 诊断 | 无V56分段计时 | SDK调用、上下文恢复、绘图/资源诊断 |

反编译确认V50/V60以下方法相同：EnsureFixtureAtWorkAsync、EnsureMotorPresentAsync、AppendEnabledChannels、BuildRenderBuffer、EvaluateCaptureQuality、CreateDisplayData、AvaPlot.Refresh。
SafeStopDevice差异是SDK停止计时与错误诊断，原停止调用及异常处理条件不变。
CaptureDirectionAsync的主要差异是计时封装、绘图传方向参数；没有改变目标点数、2秒读取超时或500ms刷新间隔。

V60/V62的CaptureDirectionAsync、EnsureFixtureAtWorkAsync、EnsureMotorPresentAsync、SafeStopDevice、AppendEnabledChannels、BuildRenderBuffer、EvaluateCaptureQuality、ScopeWindow.Render、ClearWaveformsAsync、CreateDisplayData和AvaPlot.Refresh反编译方法文本一致（忽略空白）。
因此本次对照没有附带改变采集或绘图性能策略。V61已确认的“异常指数检测”标题保留。
复核证据：`build/disabled_detr_v62/comparison/methods.json`、各方法diff、各版bundle manifest及反编译源码。

## GPU数字应该如何理解

DETR服务源码在CUDA可用时自动选择cuda:0，否则选CPU；预热后模型保留在常驻Python进程中。现场是否实际使用1080，需根据该进程、模型设备信息及显存记录确认，不能仅根据显卡型号推断。
界面通过Avalonia/Skia绘制波形，桌面显示和远程编码也涉及图形系统。主程序的3D占用不能直接当作Python模型的CUDA占用。
截图显示UU为Video Encode。微软说明任务管理器GPU百分比按进程最忙的GPU引擎呈现，不是所有引擎简单相加的整卡“剩余资源”指标：
https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/
因此25%和5%需要同时核对进程、GPU引擎和时间窗口；空闲时计算利用率低，也不等于模型没有占用显存。

采集循环await Renderer.Render，后者等待绘图锁及UI控件更新。Refresh本身提交InvalidateVisual，并不显式等待GPU完成所有绘制。
所以UI恢复/锁等待可能推迟后续读取，但仅凭当前代码和百分比尚不能证明卡在GPU绘制。V50也存在这条等待关系。

## 对照版本行为

- 构建参数DisableDetrForComparison=true，在Core中编译为停用DETR。普通构建默认启用，避免修改正式版默认行为。
- 预热入口和推理入口直接跳过。客户端EnsureProcessAsync另外拒绝启动DETR进程。
- 本发布包不携带ImpactModel目录、运行组件或权重；没有DETR图片输出。
- 窗口标题和检测区域显示停用对照版，结果表明确为“已停用”，异常指数六段分类继续保存。
- 异常指数NG或无效采集仍为总判定NG；异常指数OK但缺DETR结果时总判定待确认，不作为完成双模型检测的OK。
- 保留波形/GPU显示、异常指数预热与推理、运动流程、诊断开关、斑马纹及12列表格。

## 修改文件

- BRCDAQdemo.Core/BRCDAQdemo.Core.csproj：构建开关。
- BRCDAQdemo.Core/ImpactDetectionPolicy.cs：编译模式。
- BRCDAQdemo.Core/DetrInferenceClient.cs：禁止客户端启动模型进程。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.Detr.cs：跳过预热和推理，停用状态。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs：窗口对照标识、完成提示、停用状态写表。
- BRCDAQdemo.Core/XlsxResultWriter.cs：保留“已停用”状态。
- tools/DisabledDetrCheck/：实际TDMS推理、停用入口及发布程序启动验证。
- tools/PublishDisabledDetr.ps1：独立对照版发布。
- tools/ExtractComparisonBundles.py、tools/CompareAcquisitionMethods.py：发布程序集差异复核。

## 验证

- 对照构建成功，0警告、0错误。
- 不存在ImpactModel的环境中，预热不创建DETR客户端，直接访问客户端启动入口会被拒绝。
- 连续两轮有效TDMS分析和一轮无效采集分析后仍无DETR客户端及图片文件。
- 异常指数实测分数仍为既有基准-1.7381984625143145；详细六段分类保留。
- 结果表每轮追加一行，停用状态、待确认及无效采集NG符合预期。
- 正式发布exe以--offline启动，窗口响应、停用标题显示、异常指数模型预热，未出现DETR进程/诊断跟踪和硬件启动。
- 此处不能复现客户1080、UU和采集卡的组合环境，不能宣称已修复卡顿。

## 现场对照

发布目录：E:\李\公司安排\捷和电机\publish\20260910_115456_v62_DETR停用对照版。
完整复制新目录及现场settings.xml，确认参数和保存路径一致，退出其他版本后单独运行。保留V60以便回退。
保持UU画质/帧率等条件一致，分别连续多轮采集。当前已知可能4～5个电机不复现，少量正常结果不能排除间歇性故障。
优先记录每轮正反转采集耗时及发生卡顿的时间点，保存两版完整logs/diagnostics。

- V62仍复现：说明DETR不是该现象发生的必要条件，优先按日志检查UI/设备等待等。
- V62稳定而V60多次复现：支持DETR运行状态参与，但尚不能细分为GPU计算、显存还是其他资源影响。
- 两版都不复现：结论暂不充分，继续保留记录，不据此宣布修复。

诊断定位：sdk.read的operation_ms看SDK调用，context_resume_ms看回到调用上下文的等待；capture.preview/ui.waveform.update看数据整理及UI更新；ui.plot.draw.slow看实际绘制耗时。CPU低只提示工作可能在等待，不能单独定位等待对象。
