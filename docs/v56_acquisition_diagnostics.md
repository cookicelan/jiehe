# V56 采集停顿诊断交付

## 当前结论和边界

- 9月4日V50：107次测试，214段保存；206段从开始至保存为3秒，8段为4秒；无停止采集卡异常和自动测试异常。
- 9月7日新版：3次启动、3段保存，分别11/14/16秒，5条停止超时，2条自动测试异常。
- 用户补充：重启电脑与采集卡后，V50一轮正常；退出V50后V55第一轮正常，第二轮再次失败，第一轮已显示分析完成。
- 现场截图：i7-7700HQ，4核8逻辑处理器；内存24GB、占用约5.8GB、可用18.1GB；CPU总占用28%～33%。不能以这些截图支持内存不足或整机CPU满载，但不能排除瞬时或单线程阻塞。
- V50与V55发布程序集反编译核对：稳定检测、设备配置、运动卡检查/轮询、SafeStopDevice、通道整理相同；采集循环仅在绘图时多传方向参数。两版包内214个文件中212个一致，差异仅两份自有程序集；SDK和第三方运行组件相同。
- V55模型组件离线连续3次推理通过，空闲5秒观察区间的CPU增量为0；工作集约1204MB至1214MB，私有提交约3804MB至3873MB，线程50、句柄768至770。本机为CUDA加速环境，这不等同现场硬件复现。
- 尚未确定故障最初诱因。本版只增加观测，不宣称修复，不调整采集卡启停、超时、运动保护或模型结果。

## 修改范围

- 新增 `BRCDAQdemo.Core/AcquisitionDiagnostics.cs`：通过发布目录diagnostics.enabled启用；有界队列、独立后台批量写日志；记录进程资源、系统可用内存、完整异常。
- 修改 `BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs`：读取分段计时、运动卡检查、启停、数据复制/保存/预览、分析阶段和原始操作日志；跟踪异常指数模型进程；窗口增加诊断版标识。
- 修改 `BRCDAQdemo.Core/DetrInferenceClient.cs`：新增检测推理计时与进程跟踪。
- 修改 `BRCDAQdemo.Avalonia/Views/ScopeWindow.axaml.cs`：波形更新/清空耗时。
- 修改 `BRCDAQdemo.Avalonia/Controls/AvaPlot.cs`：记录超过50ms的绘图耗时。
- 新增 `tools/DiagnosticsCheck/`：诊断行为检查及无硬件启动检查。
- 新增 `tools/PublishAcquisitionDiagnostics.ps1`：以V55依赖构建独立版本，逐文件核对模型和原生组件哈希。
- 4份修改前源文件快照位于 `build/acquisition_diagnostics_v56/original/`；新增诊断模块无旧文件。

## 验证

- Release编译成功，0警告0错误；win-x64独立单文件发布成功。
- DiagnosticsCheck：验证UI上下文延迟可与设备调用耗时分开；返回数据不变；原始异常对象及内部异常保持；取消前未执行操作；完整多行堆栈保留；500条并发记录落盘。
- DetrCheck：模型身份校验、参考判定和置信度一致；模型替换被拒绝；异常指数仍为-1.7381984625143145；完整采集后分析入口及无效数据分支通过。此测试使用已有TDMS，不操作硬件。
- 正式exe以--offline启动：窗口响应、标题包含V56采集诊断版、两类模型预热、模型进程与系统资源记录正常；未扫描、连接或启动硬件。
- 正式模型、原生扩展和依赖由V55复制并校验一致；不覆盖V50/V55。

## 正式交付

目录：E:\李\公司安排\捷和电机\publish\20260907_102622_v56_采集停顿诊断

主程序：MotorInspection.exe

SHA256：02FCDA1E98315200FC245677426CF7F0AEA016B26C39B633FA06A88BD460DE65

现场复制完整目录，复制现场V55的settings.xml，确认自训练模型路径仍有效，再按README连续测试两轮。完整logs目录用于后续定位。

## 诊断日志读法

- `sdk.read.begin/end`：SDK函数本身耗时；无end意味着尚未返回或进程已终止。
- `sdk.read.begin`中的worker_queue_ms记录工作线程排队，end中的operation_ms记录SDK调用；resumed中的context_resume_ms记录SDK结束至调用方上下文恢复的间隔。
- `motion.check/poll`：运动卡调用排队、调用及上下文等待。
- `sdk.start/stop`：开始与停止调用耗时。
- `capture.preview`、`ui.waveform.update`：组织波形和更新控件的等待；`ui.plot.draw.slow`为实际绘制超50ms。
- `resources.process`：CPU累计毫秒（用相邻记录差分得到区间CPU时间）、工作集/私有提交字节、线程及句柄；当前程序和两个模型进程独立记录。
- `application.log`与`.error`：保留完整原始异常；换行编码成字面的反斜杠n，业务日志仍保持V55原格式。
- 写盘不在采集循环执行，但任何观测都有少量开销；日志队列超过8192条会丢弃诊断条目并计数，不丢弃采集数据。强制结束可能丢失最后约1秒记录。
