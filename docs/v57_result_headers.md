# V57 结果表列名调整

## 需求与数据来源

`推理结果.xlsx`原“模型判定”由`SaveInferenceWorkbook`读取`NgZeroMissInferenceResultText`写入，“模型分数”由`NgZeroMissInferenceScoreText`写入。这两者来自异常指数模型，包括用户选择的自训练异常指数模型。

突变异音模型由独立客户端执行，写入`突变异音检测结果.xlsx`；本次不合并两个模型的输出，也不改变判定逻辑。原“总判定”继续沿用原有异常指数与采集有效性处理，并非两个模型的联合判定。

## 新列顺序

数据名字、原始标签、电机型号、产线、电机系列、异常指数模型判定、异常指数模型分数、总判定、人工复判。

删除原“规则判定”输出列；内部仍兼容读取旧列用于保留历史判定，避免把历史规则NG、模型OK的总判定改成OK。

向旧结果表追加数据或写入人工复判时，按列名迁移到9列。支持V55/V56旧列名、更早的六段模型列名及重排列。历史数据、分数、总判定与人工复判保留；未被写入的历史日期文件不会被批量修改。

## 修改文件

- BRCDAQdemo.Core/XlsxResultWriter.cs：列删除、明确模型名称、旧表兼容、列宽。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs：去掉诊断标题中的固定V56版本号，改为“采集诊断已启用”。
- tools/TransientRuleCheck/Program.cs：更新既有表格回归检查的9列位置。
- tools/DiagnosticsCheck/Smoke.ps1：支持不绑定版本号的诊断标题。
- tools/ResultWorkbookCheck/：独立结果表写入和旧表迁移检查。
- tools/PublishResultHeaders.ps1：构建并发布V57，复制V56配套组件并校验哈希。

## 验证

- ResultWorkbookCheck通过：新表9列、新表连续追加、人工复判、旧10列表迁移、历史总判定保留、再次追加、早期别名与列重排。
- 构建和win-x64独立exe发布成功。
- 模型、原生扩展、训练组件和许可文件与V56逐文件哈希一致。
- 离线启动验证结果保存在build/result_headers_v57/smoke/checks.txt。
- 本次未连接采集卡或操作运动机构；采集停顿问题尚待现场诊断日志，本次表格修改不宣称修复该问题。

## 发布

E:\李\公司安排\捷和电机\publish\20260908_151646_v57_结果表模型列明确\MotorInspection.exe

请完整复制发布目录，并复制现场正在使用版本的settings.xml，确认自训练模型路径仍有效。保留V56诊断开关及记录功能。
