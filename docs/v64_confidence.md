# V64 DETR置信度0.4

已有项目，无目录迁移。
- tools/DetrR101/detr_r101_service.py：CONFIDENCE从0.5改为0.4，继续严格大于阈值保留有效NG框。
- tools/DetrR101/check_parity.py：参考过滤阈值同步为0.4；本次未运行该旧全流程脚本。
- tools/DetrR101/check_confidence.py：调用实际infer_pair验证0.3999、0.4排除，0.4001、0.45、0.49保留，正反转总判定、无效框排除和JSON阈值。
- tools/PublishConfidence.ps1：V64独立发布，重新编译原生组件，恢复双模型并保留实时听音；不覆盖V62/V63。

验证：边界测试通过；重新编译的inspection_runtime使用真实TDMS两台电机（四个方向）成功推理，启动消息及结果confidence_threshold均为0.4；既有OK、NG样本结果保持；模型SHA256未变。输出build/confidence_v64/real_inference/responses.json。
发布后使用--offline检查exe响应和双模型预热，不操作采集卡和电机。
这不是阈值准确率评估；降低阈值通常会保留更多NG框，需现场复核误报。
