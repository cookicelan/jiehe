# V60 电机图片归档、六段分类与表格斑马纹

现有Avalonia桌面项目，沿用代码目录。本次仅修改用户要求的输出组织和表格展示。

## 图片目录

主程序以推理表中的电机数据标识（含本轮采集时间）创建一个文件夹：

```text
数据目录/突变异音检测/电机标识_采集时间/
  正转_时频图.png
  反转_时频图.png
  正转_检测结果.png
  反转_检测结果.png
  正转_结果.json
  反转_结果.json
```

正反转不再分成两个子目录。服务响应和JSON引用同步使用新路径，界面继续显示各方向的检测图片。
不同采集时间的电机记录分开保存。已有历史方向文件夹不自动移动。

## 推理表

仍为12列，不增加突变异音置信度列。
异常指数模型判定采用本轮推理返回的六段分类名称：高置信OK、倾向OK、弱倾向OK、弱倾向NG、倾向NG、高置信NG。
该逻辑适用于默认模型和选中的自训练异常指数模型，不在写表时重新计算阈值。
总判定仍按分类所属OK/NG及突变异音模型判定汇总。采集无效、未执行和失败保持原有处理。
已有表内保存的详细分类在追加或人工复判后保留；旧记录如果只有OK/NG，保留原值，不根据当前阈值猜测历史分类。

数据行采用白色/浅蓝灰色交替底色，使用条件格式按行号计算，排序后跟随行位置。
人工复判列保留两种浅黄色交替提示。表头、筛选、数值分数和文本型号前导零保持不变。

## 修改文件

- `BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.Detr.cs`：按电机数据标识生成图片输出目录。
- `tools/DetrR101/detr_r101_service.py`：双向文件直接保存到同一目录并以方向命名。
- `BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs`：写表采用本轮模型返回的六段分类。
- `BRCDAQdemo.Core/XlsxResultWriter.cs`：保留详细分类、总判定归一化及斑马纹条件格式。
- `tools/ResultWorkbookCheck/Program.cs`：覆盖六种分类、历史迁移、人工复判和斑马纹范围。
- `tools/DetrCheck/Program.cs`：覆盖编译组件、共享目录、双向文件与JSON路径、界面路径及实际分段写表。
- `tools/PublishMotorOutputs.ps1`：基于V59生成独立V60包，替换重新编译的检测运行组件并校验其余依赖和模型一致性。

## 构建与验证

检测组件：`python tools/NativeRuntime/build_native.py inspection --current-inspection-service --stage build/motor_output_v60/native`

结果表专项检查通过，涵盖六段分类、双模型总判定、V55/V57/V58迁移及人工复判，检查产物在 `build/motor_output_v60/check01`。
新版示例包含8条模拟记录，覆盖六段分类、失败和未执行；已验证保存后的12列、分类值、斑马纹、冻结和筛选并渲染核对。
集成检查使用已有OK/NG TDMS基准运行编译后的模型服务，检查每个方向图片/JSON以及完整分析写表。
发布程序使用 `--offline` 做启动验证，不连接硬件；记录位于 `build/motor_output_v60/smoke`。

发布目录：`E:\李\公司安排\捷和电机\publish\20260910_104905_v60_电机图片归档与六段结果`。
完整复制发布目录，迁入现场settings.xml并确认自训练模型路径，退出其他版本后双击MotorInspection.exe。
必须使用本次配套ImpactModel运行组件，不能只替换exe。
