# V55 发布审计（内部开发记录，不随客户包发布）

## 正式交付
- E:\李\公司安排\捷和电机\publish\20260905_183620_v55_业务命名与运行组件封装
- 主程序：MotorInspection.exe
- 历史V54保留，不再作为本次客户交付包。
- 本次未交付的182843、183412构建已归档到build/native_v55/unreleased，不覆盖历史发布。

## 原V54问题
- DETR_R101_20260905目录和detr、backbone、transformer等模块名直接暴露实现。
- 84_TDMS_ch1_正反转六段阈值_便携推理包_V5_时域增强目录暴露实现和训练包代号。
- TrainingPipeline中的train_tdms_ch1_pair_svm.pyc等名称暴露算法。
- 21个.pyc不是明文源码，但可以被分析或尝试还原，不应视为可靠源码保护。
- install_detr_dependencies.bat、旧总安装脚本、requirements和内部验证文档泄露技术信息。
- 总安装脚本仍依赖已移除的固定矩阵图目录，会导致安装失败。

## 新交付方式
- AnomalyModel/index_runtime.cp310-win_amd64.pyd
- ImpactModel/inspection_runtime.cp310-win_amd64.pyd
- TrainingRuntime/training_runtime.cp310-win_amd64.pyd
- 三类自有代码均由原始源码编译为原生扩展，第三方依赖继续使用外部已安装环境。
- 编译前使用递归代码对象比对确认源码与V54对应字节码一致，之后仅适配模块载入和模型路径。
- 模型名改为models/model.joblib、models/model.pth；原始模型文件逐字节不变。
- 主程序改名MotorInspection.exe，设备诊断改名DeviceCheck.exe。
- EnvironmentSetup.exe为原生环境检查/安装工具，无外部脚本；支持--check只检查。
- 移除对外开发日志、源码文件、字节码、安装脚本和内部技术说明。
- 第三方许可在Notices中保留，硬件和系统DLL保留原名。
- 训练导出的独立包使用原生组件，不复制或生成.py/.pyc/.bat。

## 修改文件
- BRCDAQdemo.Core/DetrInferenceClient.cs：新组件目录、原生模块入口和模型文件路径。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs：原生工具分发、业务目录查找和新训练模型路径；保留旧用户模型兼容。
- tools/NativeRuntime/build_native.py：源码核对、结构化AST路径/载入适配及编译。
- tools/NativeRuntime/runtime_entry.py：运行入口和无源码训练导出。
- tools/NativeRuntime/EnvironmentSetup.c：中文路径不依赖脚本的环境检查工具。
- tools/NativeRuntime/publish.ps1：白名单发布、文件名审计、源码扩展名审计、模型哈希校验。
- tools/publish_detr_r101.ps1：旧打包入口转发到新流程。
- tools/NativeRuntime/validate_training.py：隔离训练及导出验证。
- tools/DetrCheck/Program.cs：新模型路径测试适配。
- tools/DetrR101/SmokeWindow.ps1：中性主程序名称及搬移后启动检查。

## 验证
- 应用和三类原生组件编译通过。
- 异常指数样本仍为-1.7381984625143145，与V54/旧参考结果一致。
- 指定突变检测权重启动校验、C#调用、结果及置信度回归通过。
- 完整采集后分析入口通过；质量无效时仍跳过模型。
- 替换检测模型文件仍被拒绝，不会污染异常指数结果。
- 从8个真实正反转样本进行隔离训练测试，缩短候选参数/阈值搜索以验证流程，不用于评价准确率。
- 训练完成，导出模型和原生组件，OK/NG示例均可推理，导出目录无源码或字节码。
- 完整发布目录复制到“build/交付验证 中文路径”后，exe窗口响应正常、两类模型预热成功。
- 最终正式exe也已以--offline启动验证，无硬件连接或真实输出操作。
- EnvironmentSetup.exe --check返回0；未改变本机运行环境。
- 原生组件仅直接依赖系统DLL和python310.dll，没有新引入需另发的编译器DLL。
- 检查输出文件名：无DETR/R101/ResNet/SVM/six_band/backbone/transformer等名称。
- 检查发布扩展名：无.py/.pyc/.pyo/.pyi/.cs/.c/.cpp/.h/.pdb/.bat/.ps1。

## 边界
- 需要64位CPython 3.10及配套环境；不可将cp310组件放到其他Python版本直接运行。
- 二进制编译提高分析难度，但不能保证绝对不可反编译；模型权重和第三方环境仍可被专业人员分析。
- 不修改模型数值、特征、阈值、硬件流程或原有音频处理。
- 未进行真实运动机构/采集卡实测。
- 编译方式参考：https://nuitka.net/user-documentation/use-cases.html#extension-module-compilation
