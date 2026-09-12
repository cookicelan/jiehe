param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260905_183620_v55_业务命名与运行组件封装'
$build = Join-Path $source 'build\acquisition_diagnostics_v56\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Diagnostic application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v56_采集停顿诊断')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'diagnostics.enabled') -Encoding utf8 -Value 'V56 diagnostic logging enabled. Remove this marker before launch to disable telemetry.'
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V56 采集停顿诊断版

用途：定位V55第一轮完成后第二轮变慢/报错的问题。本版不是已验证修复版。

运行前：
1. 完整复制本文件夹到现场电脑，与V50/V55分开存放，勿覆盖历史版本。
2. 完全退出其他版本，将现场V55文件夹中的settings.xml复制到本文件夹，保留采集参数、保存路径和自训练模型选择。
3. 若使用自训练模型，确认配置指向的模型文件仍存在。

运行：
双击 MotorInspection.exe。窗口标题应包含“V56 采集诊断版”。
程序沿用V55启动行为，会自动连接采集卡和运动控制卡并允许真实输出。
diagnostics.enabled是记录开关，请保留。

复现：
在设备恢复正常的状态下，按原流程完成第一轮，等到“采集、复位和分析完成”后再启动第二轮。
第二轮出现卡顿或异常时，先结束测试，再退出软件。请把本文件夹整个logs文件夹压缩后提供给开发人员。
不必只截取最后一条错误；第一轮和第二轮的完整记录都需要保留。

日志：
logs/YYYYMMDD.log：原有操作日志。
logs/diagnostics/：毫秒级调用记录、完整异常、当前程序和模型进程资源记录。
日志以后台批量写入；请正常退出，强制终止可能丢失最后约1秒的记录。
日志包含设备标识、文件路径和内部诊断信息，供本次故障排查使用。

本版保留V55采样率、批次、超时、运动保护、启停顺序、波形及模型判定逻辑。
仍需64位Python 3.10和V55配套环境；无需因为使用本诊断版而重新安装环境。
不要删除任何模型、运行组件或DLL。
离线启动检查：MotorInspection.exe --offline，不连接或操作硬件。
停卡异常处理仍与V55一致，旨在记录原故障；本版尚未完成现场硬件验证。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V56 采集停顿诊断版（基于V55）
- 新增可关闭的后台诊断日志，队列有上限，磁盘写入不在采集循环中执行。
- 分别记录工作线程排队、SDK调用和返回界面上下文的耗时。
- 记录运动卡检查、设备启停、数据复制/保存、波形更新及较慢绘图的耗时。
- 独立保存完整异常堆栈，原业务日志显示方式不变。
- 每秒记录当前软件、两类模型进程的CPU累计时间、内存、线程与句柄，以及系统可用内存。
- 未更换模型、驱动、SDK、阈值或采集/运动控制策略。
- 该版本是诊断交付，不宣称已修复现场故障。
'@
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) {
            throw "Dependency mismatch: $relative"
        }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\acquisition_diagnostics_v56\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
