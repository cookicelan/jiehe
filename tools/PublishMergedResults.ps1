param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260908_151646_v57_结果表模型列明确'
$build = Join-Path $source 'build\merged_results_v58\publish'
$native = Join-Path $source 'build\merged_results_v58\native\inspection\binary\inspection_runtime.cp310-win_amd64.pyd'
if (!(Test-Path -LiteralPath $native)) { throw 'Build the updated inspection runtime first.' }
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v58_双模型结果合表')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    Copy-Item -LiteralPath (Join-Path $baseline $folder) -Destination $release -Recurse
}
foreach ($file in @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')) {
    Copy-Item -LiteralPath (Join-Path $baseline $file) -Destination $release
}
Copy-Item -LiteralPath $native -Destination (Join-Path $release 'ImpactModel\inspection_runtime.cp310-win_amd64.pyd') -Force
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V58：双模型结果合表

完整复制本文件夹，退出其他版本，双击 MotorInspection.exe。
从现场原版本复制 settings.xml 到本文件夹，保留采集参数、保存路径、自训练模型选择，并检查模型路径有效。
依赖64位Python 3.10及原配套运行环境；AnomalyModel、ImpactModel、TrainingRuntime等配套文件必须保留。
本版本的ImpactModel运行组件已更新，请勿混用旧版本组件。

采集结果只追加到“推理结果.xlsx”的同一张工作表，一次正反转采集占一行。
列顺序：数据名字、原始标签、电机型号、产线、电机系列、异常指数模型判定、异常指数模型分数、突变异音模型判定、突变异音正转判定、突变异音反转判定、突变异音正转NG置信度、突变异音反转NG置信度、总判定、人工复判。
异常指数模型判定包含当前选中的自训练异常指数模型。突变异音使用配套的20260905模型。
NG置信度以百分比显示，表示突变异音NG候选的最高置信度，不是异常指数分数，也不是OK概率。
新记录：任一模型NG或采集无效，总判定NG；两种模型均OK且采集有效，总判定OK；其余待确认。
检测失败、取消或未执行均明确记录，置信度空白。人工复判列供用户填写，独立于自动判定。
程序会等两个模型处理结束再保存，不再新建或追加“突变异音检测结果.xlsx”。检测图片和单样本结果文件照常保存。

旧推理结果表在下次追加或人工复判时升级列结构，保留历史总判定及人工复判。
旧表没有的突变异音结果标为“未记录”，不重新推理、不猜测补齐；历史总判定沿用旧版口径。
已有的独立突变异音结果表不会删除，也不会自动导入本表。旧日期未写入的表不变。
采集时请关闭正在编辑的结果表，以便程序写入。

保留采集停顿诊断及diagnostics.enabled开关。本次合表不代表采集卡顿已修复。
普通启动沿用自动连接硬件流程。离线验证使用：MotorInspection.exe --offline。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V58（基于V57）
- 异常指数和突变异音结果合并为推理结果.xlsx的一行，保留双向判定及NG置信度。
- 保存时机移到双模型处理结束后，异常、取消和采集无效也记录状态，清空上轮置信度。
- 移除突变异音服务独立写表功能，重新编译随包运行组件；模型权重及预处理不变。
- 新记录总判定综合双模型，历史总判定和人工复判保留。
- 保持删除规则判定列，明确模型列名；表头及数据标识冻结、筛选、置信度百分比及人工复判底色。
- 保留V56采集停顿诊断，未改变采集和运动控制逻辑。
'@
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        $expected = if ($relative -eq 'ImpactModel\inspection_runtime.cp310-win_amd64.pyd') { $native } else { $file.FullName }
        if ((Get-FileHash -LiteralPath $expected).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) { throw "Dependency mismatch: $relative" }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\merged_results_v58\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
