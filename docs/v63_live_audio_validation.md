# V63 实时听音

基于V62停用DETR配置。已有项目，无目录迁移。

## 本次文件
- BRCDAQdemo.Core/LiveAudioMonitor.cs：每方向音频会话，100ms有界队列，NAudio独立输出，48kHz重采样，静音和资源释放。
- BRCDAQdemo.Core/BRCDAQdemo.Core.csproj：NAudio.WinMM 2.2.1（依赖Core 2.2.1）。
- BRCDAQdemo.Core/ViewModels/ScopeWindowViewModel.cs：实际采集分送ch1新数据、每方向finally关闭、取消即静音、界面属性，移除采后自动回放。
- BRCDAQdemo.Core/TdmsAudioPlaybackService.cs：停止时使进行中的文件转换失效，避免采集开始后迟到的历史回放。
- BRCDAQdemo.Avalonia/Views/ScopeWindow.axaml：实时听音开关、音量、状态。
- tools/LiveAudioCheck、tools/LiveAudioUiCheck：行为和界面验证。
- tools/PublishLiveAudio.ps1、docs/licenses：发布及许可证。

## 验证
已通过：音频缓存满时丢旧音频；原始采集数组不变；灵敏度换算；无数据静音；非法数值限幅；停止后拒收迟到数据；25600/51200/102400Hz的1kHz信号输出仍为1kHz；停止清除重采样器尾音；重复停止只释放一次；连续100次启停；初始化失败和播放中断；真实Windows默认输出的静音信号启停。
10,000组1024点输入/输出（200秒源数据）开发机检查耗时约156ms，不代表客户电脑负载。
界面检查覆盖开关/音量双向绑定、采集中模式锁定、1600x900和1360x720两种尺寸的双波形可见性。
最终exe另以--offline检查窗口响应、异常指数模型预热及DETR停用状态。检查产物放在build/live_audio_v63。

没有运行客户采集卡/电机，未验证实际耳机音量、感知延迟和UU远程下的连续采集。音频设备目标缓冲80ms，软件缓存最大100ms；驱动和蓝牙可能产生额外延迟。

## DETR权重核对（2026-09-11）
V60和V61发布文件ImpactModel/models/model.pth均为续训目录resume_148_to_200/weights/best_epoch_weights.pth的副本。
SHA256：6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227。
训练根目录weights/best_epoch_weights.pth为另一份文件，SHA256：BEC967A24275C4E77C61241A6858959765BA66BA0AD8F46ABF115BD220D271BB。
V62和本次V63均不包含DETR权重或ImpactModel，不自动恢复模型或替换权重。
