param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260910_115456_v62_DETR停用对照版'
$build = Join-Path $source 'build\live_audio_v63\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:DisableDetrForComparison=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Live audio application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v63_实时听音_DETR停用')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Copy-Item -LiteralPath (Join-Path $source 'docs\licenses\NAudio-2.2.1-license.txt') -Destination (Join-Path $release 'Notices')
Copy-Item -LiteralPath (Join-Path $source 'docs\licenses\WDL-resampler-source-notice.txt') -Destination (Join-Path $release 'Notices')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V63：实时听音（沿用V62，DETR仍停用）

使用：完整复制本文件夹至客户电脑的新目录，退出旧程序，将现场旧版本settings.xml复制到本目录并确认保存路径及模型配置，再双击MotorInspection.exe。
保留AnomalyModel、TrainingRuntime、Notices和DLL等依赖；沿用现场64位Python3.10及异常指数模型环境。
不要仅复制exe，也不要覆盖历史发布包。

实时听音：
1. 将客户耳机设为Windows默认音频输出，确认系统未静音。
2. 采集界面“采集时实时听音（ch1）”默认勾选，耳机音量默认30%，可在采集过程中调整，0%静音。
3. 正转、反转各自实际采集期间播放传感器ch1振动信号；等待稳定、升速、换向间隔、保存与分析阶段均不自动发声。
4. 正常完成、停止、取消、异常退出采集或关闭程序时关闭监听并清除缓存，不延迟回放整段数据。
5. 没有启用ch1则静音；音频设备不可用会提示并继续采集。更换耳机或默认输出后，下一次采集会重新打开默认设备。
6. 开关和音量本版不写入settings.xml，每次启动恢复开启、30%。
7. 数据回放页保留手动TDMS回放；它只在主动点击时播放，采集流程中不允许启动历史回放。

音频来自振动传感器，不是麦克风录音。监听侧按固定5g满量程换算、去除低频直流、限幅并转为48kHz播放，保留原始时长和音调；不改动TDMS数据或模型输入。
采用100ms有界软件缓存及80ms音频设备目标缓冲，实际耳机延迟还取决于Windows和设备，蓝牙耳机可能额外延迟。落后时丢弃旧音频，不丢弃采集数据。
采集未读到新数据时输出静音，音频设备异常不会替代采集结果。相关启动、停止、丢弃音频点数及错误写入业务日志。

版本说明：本版继续禁用DETR启动、预热与推理，不带ImpactModel或.pth权重；异常指数模型仍启用。突变异音结果为已停用，此包仍为对照用途，不冒充完整双模型检测。
采集卡读取批量、刷新周期、运动控制及表格沿用原实现。实时听音不是对UU卡顿原因的确认或修复，仍需现场连续采集验证。
离线启动：MotorInspection.exe --offline（不连接硬件）。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V63 基于V62，新增实时听音
- 新增ch1流式音频输出与采集界面开关、音量、状态。
- 每次读取仅分送新增ch1数据，不增加SDK读取，不复制累计数据。
- 100ms有界缓存、缺数静音、保留音调的重采样；音频设备调用与采集读数分开。
- 每方向结束、取消及退出静音并释放输出设备；移除原采后自动WAV回放。
- 历史手动回放在采集开始时停止，同时使未完成的WAV转换失效，避免迟到播放。
- 固定NAudio.WinMM/Core 2.2.1，许可证随包。
- 延续V62停用DETR、异常指数六段分类、合表和斑马纹。
'@
foreach ($folder in @('AnomalyModel','TrainingRuntime')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) { throw "Dependency mismatch: $relative" }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\live_audio_v63\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
