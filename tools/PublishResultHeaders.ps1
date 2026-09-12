param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260907_102622_v56_采集停顿诊断'
$build = Join-Path $source 'build\result_headers_v57\publish'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v57_结果表模型列明确')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V57：结果表模型列明确

运行：完整复制本文件夹，退出其他版本，双击 MotorInspection.exe。
请将现场正在使用的版本中的settings.xml复制到本文件夹，保留保存路径、采集参数及自训练模型选择；确认所选模型路径有效。
程序沿用原启动行为，会自动连接采集卡和运动控制卡并允许真实输出。
依赖仍为64位Python 3.10及原配套环境，全部模型与组件必须随文件夹保留。

推理结果.xlsx现在为9列：
数据名字、原始标签、电机型号、产线、电机系列、异常指数模型判定、异常指数模型分数、总判定、人工复判。
原“模型判定”“模型分数”来自异常指数模型（包含选中的自训练异常指数模型），不来自突变异音模型。
“规则判定”列已移除。下次向已有结果表追加数据或写入人工复判时，会按新列名整理旧表，保留其他历史数据、分数、总判定和人工复判。
不会自动批量修改历史日期目录中未被写入的表格。

突变异音模型仍单独输出“突变异音检测结果.xlsx”。本次未改变两种模型的数值、判定或合并方式。
“总判定”继续沿用原有异常指数及采集有效性处理，不是两个模型的联合判定。

保留V56诊断功能及diagnostics.enabled开关，窗口提示“采集诊断已启用”。
卡顿排查请提供完整logs文件夹，含logs/diagnostics下的详细记录。
本次修改表格输出，不代表之前的采集卡顿已修复。
离线验证命令：MotorInspection.exe --offline，不连接硬件。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V57（基于V56）
- 推理结果表删除规则判定列。
- 模型判定改为异常指数模型判定，模型分数改为异常指数模型分数。
- 按旧列名兼容迁移，保留历史模型分数、总判定和人工复判，避免列移动造成错位。
- 加宽模型列以完整显示名称。
- 诊断标识改为不包含固定版本号，继续保留采集停顿诊断记录。
- 模型、采集及运动控制逻辑不变。
'@
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) {
            throw "Dependency mismatch: $relative"
        }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\result_headers_v57\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
