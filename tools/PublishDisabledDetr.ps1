param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260910_104905_v60_电机图片归档与六段结果'
$build = Join-Path $source 'build\disabled_detr_v62\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:DisableDetrForComparison=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Comparison application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v62_DETR停用对照版')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V62：DETR停用对照版

目的：与V60对照，验证UU远程开启时的采集停顿是否与突变异音模型有关。
本版启动不加载、不预热DETR，采集后不做DETR推理，不生成其图片。窗口标题、检测区域和结果表明确显示已停用。
编译开关禁止模型客户端启动，本包不含ImpactModel目录及DETR权重。
采集卡启停、读数、超时、波形刷新、运动控制、异常指数模型和采集诊断沿用V60；保留V61已确认的“异常指数检测”界面标题。
界面绘图仍可能使用GPU，所以本版不是“所有GPU功能停用版”。

使用：完整复制本文件夹到一个新目录，退出V60/V61等旧程序，复制现场原版本的settings.xml到本目录并确认保存目录及模型路径，再双击MotorInspection.exe。
不要覆盖旧发布包；请保留AnomalyModel、TrainingRuntime、依赖DLL、Notices和diagnostics.enabled。
仍需现场已有的64位Python3.10及异常指数模型运行环境。普通启动会沿用自动连接硬件流程。

表格保持12列、斑马纹和异常指数六段分类。突变异音列为“已停用”。
没有DETR结论时：异常指数NG或采集无效，总判定NG；异常指数OK时总判定待确认，不冒充双模型OK。
此包用于现场对照，不作为完成双模型检测的生产结论。

建议对照：同一电脑、采集卡、参数、UU画质/帧率条件下，V60和本版分别连续采集多轮；保证先退出另一个版本。
记录每次正反转点数从0到目标所需时间，而不只观察GPU百分比。一次正常不足以排除间歇卡顿。
若本版在开启UU后仍卡顿，说明DETR不是该现象发生的必要条件；继续检查界面渲染、调度和设备通信。
若本版稳定而V60可重复变慢，则支持DETR运行状态参与问题，但尚不能单凭这个对照确定是CUDA、显存还是其他资源因素。
请保留两版完整logs，尤其logs/diagnostics：sdk.read、context_resume_ms、capture.preview、ui.waveform.update、ui.plot.draw.slow用于区分设备读数与界面等待。

离线启动验证：MotorInspection.exe --offline，不连接硬件。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V62（V60功能基础上的DETR停用对照版，保留V61标题修正）
- 新增构建开关DisableDetrForComparison=true，默认普通构建仍启用DETR。
- 跳过启动DETR预热、后续DETR推理，并在客户端底层禁止启动其进程。
- 对照版不携带ImpactModel组件和模型文件；不会创建DETR图片目录。
- 标明停用状态，保留异常指数六段分类，缺少第二模型结果不误判双模型OK。
- 采集/运动/绘图/异常指数推理流程不做性能改动，保留诊断日志用于单变量对照。
'@
foreach ($folder in @('AnomalyModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) { throw "Dependency mismatch: $relative" }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\disabled_detr_v62\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
