param([Parameter(Mandatory=$true)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260908_170913_v59_移除突变置信度'
$build = Join-Path $source 'build\motor_output_v60\publish'
$native = Join-Path $source 'build\motor_output_v60\native\inspection\binary\inspection_runtime.cp310-win_amd64.pyd'
if (!(Test-Path -LiteralPath $native)) { throw 'Build the updated inspection runtime first.' }
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v60_电机图片归档与六段结果')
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
电机检测软件 V60：电机图片归档、六段结果与斑马纹

完整复制本文件夹，退出其他版本，双击 MotorInspection.exe。
从现场原版本复制 settings.xml 到本文件夹，保留采集参数、保存路径、自训练模型选择，并检查模型路径有效。
依赖64位Python 3.10及原配套运行环境；AnomalyModel、ImpactModel、TrainingRuntime等配套文件必须保留。
本版本的ImpactModel运行组件已更新，请勿混用旧版本组件。

采集结果只追加到“推理结果.xlsx”的同一张工作表，一次正反转采集占一行。
列顺序：数据名字、原始标签、电机型号、产线、电机系列、异常指数模型判定、异常指数模型分数、突变异音模型判定、突变异音正转判定、突变异音反转判定、总判定、人工复判。
异常指数模型判定包含当前选中的自训练异常指数模型。突变异音使用配套的20260905模型。
异常指数模型判定记录高置信OK、倾向OK、弱倾向OK、弱倾向NG、倾向NG或高置信NG，直接采用本轮模型返回的分段。旧记录仅有OK/NG时保留原值，不按当前阈值猜测历史分段。表格仍为12列，不包含突变异音置信度，异常指数分数保留。数据区加斑马纹，人工复判列保留淡黄色提示。
新记录：任一模型NG或采集无效，总判定NG；两种模型均OK且采集有效，总判定OK；其余待确认。
检测失败、取消或未执行均明确记录。人工复判列供用户填写，独立于自动判定。
程序会等两个模型处理结束再保存，不再新建或追加“突变异音检测结果.xlsx”。检测图片统一保存在“突变异音检测/电机标识_采集时间/”内。同一电机正反转共用一个文件夹，含正转_时频图.png、反转_时频图.png、正转_检测结果.png、反转_检测结果.png、正转_结果.json、反转_结果.json。旧方向文件夹不批量移动。

旧推理结果表在下次追加或人工复判时升级列结构，删除旧表的两列突变异音置信度，保留历史判定及人工复判。
旧表没有的突变异音结果标为“未记录”，不重新推理、不猜测补齐；历史总判定沿用旧版口径。
已有的独立突变异音结果表不会删除，也不会自动导入本表。旧日期未写入的表不变。
采集时请关闭正在编辑的结果表，以便程序写入。

保留采集停顿诊断及diagnostics.enabled开关。本次合表不代表采集卡顿已修复。
普通启动沿用自动连接硬件流程。离线验证使用：MotorInspection.exe --offline。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V60（基于V59）
- 突变异音输出按每次电机采集建一个文件夹，正反转图片及JSON以方向命名，不再创建方向子目录。
- 重新编译检测运行组件，返回界面的图片路径同步更新；模型权重和推理算法不变。
- 推理结果表增加隔行底色，人工复判区域保留淡黄色提示。
- 异常指数模型判定记录实际六段分类名称，不再压缩为OK/NG；总判定仍按双模型OK/NG汇总。
- 兼容历史表、人工复判，保留12列且不输出突变置信度。
'@
foreach ($folder in @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $baseline $folder) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($baseline, $file.FullName)
        $expected = if ($relative -eq 'ImpactModel\inspection_runtime.cp310-win_amd64.pyd') { $native } else { $file.FullName }
        if ((Get-FileHash -LiteralPath $expected).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) { throw "Dependency mismatch: $relative" }
    }
}
Set-Content -LiteralPath (Join-Path $source 'build\motor_output_v60\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
