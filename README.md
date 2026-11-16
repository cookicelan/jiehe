# 捷和电机 · Algocade 双工位客户端

2026-10-16 开发版。C# / .NET 10 / Avalonia 12，使用 MVVM。一个 Algocade 工程同时采集 CH1、CH2；A（左）= CH1，B（右）= CH2。PLC 协议与点位尚未接入，生产程序不会自动模拟 PLC 或控制真实机械。

2026-10-21：按客户先在实验室验证的安排，保存当前开发成果并暂停本工程开发。后续暂回原运动控制卡版本推进电柜方案；本工程保留，PLC 通信仍未接入。

## 运行与联调

开发环境需要 .NET 10 SDK；运行电脑需独立安装兼容的 Algocade、许可证及采集卡驱动。客户独立发布包在明确要求打包时再生成。

```powershell
dotnet run --project Jiehe.Algocade.Desktop
```

点击“连接采集”后启动本程序拥有的无头 Runtime，校验接口、准备并订阅十路端点。采集卡状态区分未连接、待双通道数据、持续接收、数据超时；Run 启动请求被接受不代表真实设备已运行。

“手动联调”显式展开 A/B 正反转联调按钮：先三秒正转采集，按设置等待，再三秒反转采集。以收到的三秒样本边界推进，不等待图片和 SVM；不会控制通电、换向、门、气缸或运动机构。使用真实设备时必须自行准备外部电机时序。默认不连接、不触发、不播放合成数据。

耳机只在正转、换向等待、反转期间播放有效工位；换向时使用连续标定波形，不依赖已经结束的采集 Scope。反转结束、停止、断开和关闭时静音。音频失败显示独立错误，不伪装成正常播放。

## MVVM 与分层

```text
Jiehe.Algocade.Core/
  Models/             Model：产品周期、工位、方向、结果、配置快照
  Interfaces/         采集、听音、SVM、PLC、记录存储接口
  Services/           采集归属、结果汇总、旁路判稳
Jiehe.Algocade.Infrastructure/
  Algocade/           静态 gRPC、十路订阅、进程与 Run 生命周期
  Audio/              独立播放线程、有界缓冲、重采样与静音门控
  Svm/                常驻 Python 内存推理客户端
  Plc/                明确标记的手动联调事件源；真实适配器待厂家确认
  Persistence/        设置、业务记录、今日统计数据
  Archives/           已提交 Run 归档整理
  Logging/            有界后台日志写入
  Compatibility/      旧四端点归档格式检查，仅用于回归和旧联调工具
Jiehe.Algocade.Desktop/
  Views/              View：固定双工位、正反转大图，支持放大
  ViewModels/         ViewModel：属性、命令、页面状态
  Controls/           低点数波形显示
  Composition/        实际服务装配
AlgocadeProject/      用户交付的完整单工程、公开契约和模型
SvmRuntime/          原 V69 特征计算、模型及新的内存服务适配
tests/               xUnit / Avalonia Headless / Python 验证
tools/RuntimeCheck/  显式环境联调入口
```

Core 不引用 Avalonia、gRPC、NAudio 或 Algocade 程序集。界面仅通过 ViewModel 消费业务状态；图像解码与限频刷新在界面侧完成。原有四端点 CycleRunner/CaptureArchive 不属于当前 Desktop 的生产采集路径。

## 并发与数据正确性

- 连续波形先进入听音旁路；不等待磁盘、SVM、时频图显示。音频独立线程，缓冲上限 200 ms，首次预缓冲约 40 ms，输出重采样至 48 kHz。此设计不等于已经通过现场无卡顿验收。
- 正式三秒波形结束即可触发下一方向。Scope 字典同时保留多个周期的在途图片和判定，晚返回结果按原 RunId/ScopeId 归属，不覆盖当前新产品。
- 触发前固定内部周期 ID、工位、方向、配置；不依赖二维码。一次触发同时产生两路数据，业务判定只使用当时有效工位的通道。
- 样本数、索引、采样率、单位、Scope 边界和流序列均校验。空载荷结束帧保留此前结果；缺失布尔值不等于 false。原图和叠加图按原尺寸、格式、stride 等比例显示。
- 判稳沿用三个 0.1 秒窗的中位数相邻斜率与幅值/RMS 限制。它在旁路处理，正式采集开始时冻结记录，不拦截听音或采集。电机运行中的最新判稳值不替代开始时的记录。
- SVM 和记录写入使用有上限的后台队列。后台长期积压时，旧周期明确标记未判定，保留原始 Run 归档，不以无限增长内存或拒绝新的正常听音窗口处理。
- 设置在产品入站时冻结。同一秒多件产品通过内部唯一 ID 区分；业务记录带修订序号，防止并发旧快照覆盖新判定。
- 无法确认的采集、短记录、结果缺失、SVM 错误均不报告 OK。协议身份或采集边界失效时要求重新连接，不能猜测后续数据归属。

## SVM

复用 V69 的 `model.joblib` 和时域特征实现。它是**正反转联合模型**，不是两个独立方向模型。两处 SVM 状态展示同一个本件联合判定，提示中显示分数与分段。

客户端将标定后的 g 波形通过 stdin 发送给常驻 Python 服务；不依赖 Algocade 的 TDMS 关闭，不读取仍在写入的文件，也不为推理另存采集 TDMS。进程采用单线程数值计算配置和较低优先级。

已验证 Python 3.10 x64；依赖版本见 `SvmRuntime/requirements.txt`。Algocade 运行本身不依赖该 Python 设置。参数页关闭 SVM 后为“仅采集听音”，仍展示 Algocade 实际返回的图片结果；由于当前工程没有推理开关，这不会停止 Algocade 内部的 ONNX 分支。该模式不产生完整软件总判定，也不计入 OK/NG 统计。

## PLC 预留

`IPlcClient` 预留连接状态、事件接收、请求确认、结果回传。`PlcEvent` 包含来源会话、序号、工位、周期身份、事件类型；重复末次请求不会重复采集，相同序号不同内容或周期不匹配会拒绝处理。

待厂家确认：通信协议和点位、产品/周期身份生成方式、正反转正式测量窗口、事件保持及确认方式、结果最晚回传时间、未判定/掉线/听音故障时设备策略。当前 `ManualPlcClient.IsConnected` 始终为 false，真实硬件确认与结果写入接口明确不支持，不发送假成功。

## 保存与归档

默认根目录为 `%LOCALAPPDATA%/JieheMotor/Algocade/results`，可设置；设置文件为同级 `settings.json`。目录与 Python 路径修改后重启生效。客户只配置业务参数，不配置 Algocade 安装目录或 Workflow 路径。

```text
数据根目录/
  Algocade原始归档/      Algocade 直接写入的按 Run 归档
  已整理归档/           Run 关闭、提交后整理；内部文件名保持完整
  records/yyyyMMdd/     每件业务记录、方向别名、RunId/ScopeId、判稳及结果
  logs/yyyyMMdd.log     后台运行日志
```

通过 `--archive-root`、PrepareRequest 的归档字段启用 Runtime 原生保存。当前公开契约按整个 Run 提交，持续运行期间不搬动 TDMS。断开或正常退出、确认 Runtime 收尾后再后台整理；同盘移动，跨盘复制核对 SHA256 后移除源文件。归档不符合已知目录形态时保留原处并记日志。每次搬运在 `ui_location.json` 保留前后路径。

当前选择的连续波形端点也属于 Run 原生归档，因此长时间运行可能同时保存连续波形和正式采集波形。它不是“每次触发必然产生一个独立 TDMS 文件”；逐次导出若需要由作者另行提供接口。包含多件/多方向的 Run TDMS 不会整体改名为某一个方向。

每个方向业务别名格式为 `OK/NG_产线_系列_型号_年月日_时分秒_正转/反转`。尚无最终判定使用“未判定”前缀；文件关联与同秒防重名采用内部 ID。

## 验证

```powershell
dotnet test Jiehe.Algocade.slnx --logger 'trx;LogFileName=regression.trx' --results-directory build/TestResults
python -m unittest discover -s tests/python -v
dotnet run --project tools/RuntimeCheck -- --dual-probe
dotnet run --project tools/RuntimeCheck -- --audio-smoke
dotnet run --project tools/RuntimeCheck -- --svm-smoke 'C:/Python310/python.exe'
```

Python 的原 V69 对照用例需要本工作区已有的原 V69 交付包和测试用 npTDMS；仅使用合成数据。Windows 音频检查使用静音信号。双通道 probe 不发送产品采集触发或任何机械控制。

实际结果见 `docs/20261016_双工位MVVM验证记录.md`；9 月 20 日记录仅为历史联调，不能替代新版本真机验收。2026-10-21 在本目录初始化独立本地 Git 仓库以保存暂停前成果；未配置远程仓库，未远程发布。
