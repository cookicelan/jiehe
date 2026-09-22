param(
    [Parameter(Mandatory=$true)][string]$Dotnet,
    [string]$Baseline
)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
if (!$Baseline) { $Baseline = Join-Path $project 'publish\20260911_152144_v64_实时听音_DETR置信度04' }
$folders = @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')
$files = @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')
foreach ($name in ($folders + $files)) {
    if (!(Test-Path -LiteralPath (Join-Path $Baseline $name))) { throw "Missing V64 dependency: $name" }
}
$build = Join-Path $source 'build\waveform_v65\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:DisableDetrForComparison=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v65_低负载波形')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in $folders) { Copy-Item -LiteralPath (Join-Path $Baseline $folder) -Destination $release -Recurse }
foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $Baseline $file) -Destination $release }
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V65：低负载波形，双模型与实时听音

运行：完整复制本文件夹至客户电脑的新目录，退出旧程序，将现场settings.xml复制到本目录，核对保存位置、运动参数和模型路径，然后双击MotorInspection.exe。
保留本目录全部依赖。沿用V64的64位Python3.10及双模型环境。不要覆盖旧版本或只复制exe。

波形绘制由约2万点/通道改为最多2048点，实时刷新由0.5秒一次改为1秒一次。
按时间分段保留最大值、最小值及原始时间位置；首末点保留。图例峰峰值和均值取全部采样点。
减少的只是绘图点，采样率、每方向采集时长、SDK读数块、TDMS点数、模型输入和听音数据不变。
波形每秒更新一次是本版预期行为；已采点数仍按采集进度更新。

采集界面新增“实时波形（1秒/帧）”，默认勾选。
取消勾选后，实际采集期间不更新波形，每个方向采集和保存结束后仍显示该方向完整时段的峰值包络。
开关在开始采集前调整，本次程序运行期间保留选择，重启默认开启。音频开关单独控制。
夹具检查仍按原0.5秒间隔检查，不随波形关闭或降频而停用。

现场对照：
1. 保持UU、听音和双模型等条件一致，先勾选“实时波形”连续采集多轮，记录是否变慢。
2. 下轮开始前取消勾选“实时波形”，继续多轮对照。不要同时改变其他设置。
3. 若再次卡顿，记下时刻、方向和点数，保留本目录logs及logs\diagnostics。
   诊断记录可区分SDK读数耗时、线程调度/界面恢复延迟、预览更新时间。
本问题是间歇性的，一次正常不能证明修复。关闭波形后正常也不能单独证明GPU是根因。

本版保留DETR预热和推理，有效NG框置信度严格大于0.4；异常指数六段分类、合表斑马纹和图片按电机归档沿用V64。
实时听音默认开启、30%音量，实际采集期间播放，停止或采集结束自动静音。
离线检查：MotorInspection.exe --offline（不连接硬件）。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V65
- 每通道波形显示最多2048个点，使用分段峰值包络保留正负尖峰和原始时间坐标。
- 实时波形刷新间隔从500ms改为1000ms；独立保留500ms夹具检查。
- 新增实时波形开关，关闭时跳过采集中预览，采集结束仍显示波形。
- 波形图例改用完整数据计算峰峰值和均值。
- 标题标记V65，日志记录波形模式，便于现场对照。
- V64双模型运行组件、模型文件、实时听音、采样及存储逻辑保留。
- 已做离线代码和界面验证；客户采集卡与UU环境下的实际效果仍需现场验证。
'@
# Verify every copied dependency, including both native runtimes and model weights.
foreach ($name in ($folders + $files)) {
    $baselinePath = Join-Path $Baseline $name
    $dependencyFiles = if (Test-Path -LiteralPath $baselinePath -PathType Container) {
        Get-ChildItem -LiteralPath $baselinePath -File -Recurse
    } else { Get-Item -LiteralPath $baselinePath }
    foreach ($dependency in $dependencyFiles) {
        $relative = $dependency.FullName.Substring($Baseline.TrimEnd('\','/').Length).TrimStart('\','/')
        if ((Get-FileHash -LiteralPath $dependency.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) {
            throw "Dependency mismatch: $relative"
        }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\waveform_v65\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
