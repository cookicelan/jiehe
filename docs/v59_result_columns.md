# V59 删除突变异音置信度列

现有项目，目录结构不变。按用户要求从统一推理结果表删除正转和反转的突变异音NG置信度列。

## 输出字段（12列）

数据名字、原始标签、电机型号、产线、电机系列、异常指数模型判定、异常指数模型分数、突变异音模型判定、突变异音正转判定、突变异音反转判定、总判定、人工复判。

模型内部置信度计算及判定阈值不变，异常指数分数仍保留。两种模型结果继续在同一行保存。
已有V58表格在下次追加或人工复判时按表头迁移为12列，删除两列置信度，保留其他历史结果和人工复判。未写入的历史文件不做批量修改。

## 修改文件

- `BRCDAQdemo.Core/XlsxResultWriter.cs`：移除两列及写表参数，调整列宽、数值列、筛选范围和人工复判列位置。
- `BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs`：不再向写表器传递置信度。
- `tools/ResultWorkbookCheck/Program.cs`：同步12列检查及示例，验证V58迁移保留判定和人工复判。
- `tools/DetrCheck/Program.cs`、`tools/TransientRuleCheck/Program.cs`：同步旧检查中的结果列位置。
- `tools/PublishSimplifiedResults.ps1`：基于V58生成独立V59发布目录，配套模型与运行组件沿用V58并校验一致性。
- 更新用户预览示例为12列。

## 验证及发布

结果表专项检查通过，包括V55/V57/V58迁移、NG/OK/失败/取消/无效采集、总判定和人工复判。
示例文件已检查12列、8条模拟记录、无突变置信度列、型号前导零、数值分数、冻结表头和筛选。
应用发布成功，最终目录：`E:\李\公司安排\捷和电机\publish\20260908_170913_v59_移除突变置信度`。
离线启动验证记录位于 `build/result_columns_v59/smoke/checks.txt`。

完整复制发布文件夹，保留配套模型与运行组件，复制现场旧版settings.xml并检查路径，退出旧程序后双击MotorInspection.exe。
