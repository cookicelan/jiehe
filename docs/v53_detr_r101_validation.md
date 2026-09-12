# V53：指定DETR ResNet101权重，SVM恢复原状

本版纠正v52将修改对象误认为SVM的问题。正式交付使用v53，不使用v52。

## 指定模型

权重来源：`E:\PyCharmMiscProject\NI模型训练\logs\20260905_121208_R101_训练集V2_200轮\resume_148_to_200\weights\best_epoch_weights.pth`。

SHA256：`6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227`。

DETR ResNet101、单类NG、100个查询、输入257x599、FP32。沿用训练项目的`nets`和`preprocess_input`，严格加载权重，不使用Ultralytics RT-DETR。

TDMS预处理与`NI模型训练/tools/infer_tdms_r101_0824.py`一致：51200Hz、3秒、ch1优先；STFT窗512/步长256；逐频率时间中位数自归一化；ratio上限5的jet图像，再进行ImageNet RGB标准化。该处理仅用于DETR，不改变音频回放幅值或SVM特征。

置信度严格大于0.5的有效NG框保留；任一方向存在NG框，DETR整电机结果为NG。显示的是NG置信度，范围0至1，不是SVM决策分数。

## SVM保持不变

- 撤回v52添加的SVM指纹锁定、自训练模型启动限制、禁止旧包回退及SVM表格新增列。
- SVM发布包从v51完整复制，所有文件逐一核对SHA256一致。
- SVM加载、常驻推理、单次回退、默认路径查找、自训练激活、设置恢复和写表函数，与修改前快照比较一致。
- 原有SVM模型分数、总判定和两张表格结构不变；DETR独立显示、独立写表。

## 新增文件

- `BRCDAQdemo.Core/DetrInferenceClient.cs`：独立DETR服务进程、UTF-8通信、身份校验、超时及退出处理。
- `BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.Detr.cs`：DETR界面状态及采集后的推理。
- `tools/DetrR101`：服务、预处理、依赖安装、源码对照测试及启动检查。
- `tools/DetrCheck`：软件调用联调和SVM不变性检查。
- `tools/publish_detr_r101.ps1`：编译轻量字节码、指定权重打包、SVM文件一致性检查。

现有采集ViewModel新增DETR预热、质量规则跳过后的调用和退出清理；采集界面新增DETR检测图标签，原固定矩阵时频图保留。新增离线验证参数`--offline`，正常启动的硬件行为保持原样。

## 验证结果

- Release编译通过，0警告、0错误。
- 两台电机的正反转共4份TDMS，图像像素与输入张量逐元素匹配原项目。
- CUDA服务与原项目CUDA推理、CPU服务与原项目CPU推理分别对比通过。
- CUDA样本`20260902_153715`：正转NG置信度0.0144057283，反转0.00000310934，DETR结果OK。
- CUDA样本`20260902_103426`：正转NG置信度0.8998454809，反转0.9060253501，DETR结果NG。
- CPU/CUDA存在小幅浮点数值差异，不宣称跨设备逐位一致；这4份样本的判定一致。
- C#实际服务调用通过；中文路径、图像文件、结果及置信度通过。
- 指定DETR权重被替换时拒绝结果；DETR成功或失败均不会改写SVM分数。
- SVM样本`20260902_153715`仍为`-1.7381984625143145`，与此前一致。
- 独立DETR结果表重复追加保留旧行；模型身份写入成功。
- 正式exe以离线模式启动，窗口正常响应，日志确认指定DETR权重预热成功；截图可见DETR R101状态，未启动硬件连接。
- 发布目录无明文`.py`、`.cs`及调试`.pdb`，权重指纹与用户提供文件相同。

这些是功能及一致性回归，不是模型准确率评估。真实硬件及客户电脑仍需现场验收。

## 输出及部署

发送完整v53文件夹。DETR输出位于当天数据目录中的`DETR_R101`及独立的`DETR推理结果.xlsx`。旧SVM的`推理结果.xlsx`及历史推理表不被DETR修改。

本版使用Python 3.10字节码和外部PyTorch环境，不携带庞大的PyTorch依赖。缺失依赖时运行`install_detr_dependencies.bat`。脚本保留可导入的现有PyTorch环境；未安装时默认安装CPU版。可通过`BRC_DETR_PYTHON`指定DETR专用Python解释器，不影响SVM解释器。

字节码和.NET二进制不保证无法反编译。
