param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260911_140622_v63_实时听音_DETR停用'
$impact = Join-Path $project 'publish\20260910_113232_v61_异常指数检测标题\ImpactModel'
$native = Join-Path $source 'build\confidence_v64\native\inspection\binary\inspection_runtime.cp310-win_amd64.pyd'
if (!(Test-Path -LiteralPath $native)) { throw 'Build updated inspection runtime first.' }
$build = Join-Path $source 'build\confidence_v64\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:DisableDetrForComparison=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v64_实时听音_DETR置信度04')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath $impact -Destination $release -Recurse
Copy-Item -LiteralPath $native -Destination (Join-Path $release 'ImpactModel\inspection_runtime.cp310-win_amd64.pyd') -Force
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V64：实时听音、DETR置信度0.4（双模型启用）

本版恢复DETR预热与推理，使用20260905续训的原权重；模型文件没有替换。
有效NG检测框置信度严格大于0.4才保留，等于0.4不保留。任一方向有保留框，DETR整电机判NG。
阈值由0.5降低到0.4会增加检出，也可能增加误报。尚未进行完整标注集准确率评估。
本版不是DETR停用对照包；V62/V63旧包可继续用于停用对照。

运行：完整复制本文件夹至客户电脑新目录，退出旧程序，将现场settings.xml复制到本目录并检查保存路径、模型路径；双击MotorInspection.exe。
需要原64位Python3.10及双模型运行环境，保留AnomalyModel、ImpactModel、TrainingRuntime、Notices、依赖DLL等全部文件。
不要混用旧ImpactModel运行组件，否则阈值可能仍为0.5。不要覆盖历史发布目录。

实时听音沿用V63：耳机设为Windows默认输出。采集界面默认开启ch1听音、30%音量，可调整至0%静音。正反转实际采集时播放；采集结束、停止、异常时静音。等待稳定、升速、换向、保存和分析时不自动播放。手动TDMS回放保留。
表格仍为12列，包含异常指数六段分类、突变异音结果及斑马纹，不增加置信度列。
音频功能不改变采集原始数据；本版不表示UU远程卡顿问题已经修复。
离线验证：MotorInspection.exe --offline，不连接硬件。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V64
- DETR置信度阈值由0.5调整为0.4，保留严格大于阈值的有效NG框。
- 重新编译ImpactModel原生组件，返回消息和方向结果JSON同步记录confidence_threshold=0.4。
- 恢复双模型预热与推理，使用原续训权重和原时频预处理。
- 保留V63实时听音、现有合表、六段分类、斑马纹和每电机图片归档。
- 历史V62/V63停用对照包保持不变。
'@
foreach ($folder in @('AnomalyModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) { throw "Dependency mismatch: $relative" }
    }
}
if ((Get-FileHash -LiteralPath (Join-Path $impact 'models\model.pth')).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release 'ImpactModel\models\model.pth')).Hash) { throw 'Model mismatch.' }
Set-Content -LiteralPath (Join-Path $source 'build\confidence_v64\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
