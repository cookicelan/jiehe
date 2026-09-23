param(
    [string]$Dotnet = 'dotnet',
    [string]$Baseline,
    [string]$PublishRoot
)
$ErrorActionPreference = 'Stop'
$source = Split-Path $PSScriptRoot -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
if (!$Baseline) { $Baseline = Join-Path $project 'publish\20260914_161354_v65_低负载波形' }
if (!$PublishRoot) { $PublishRoot = Join-Path $project 'publish' }
$Baseline = (Resolve-Path -LiteralPath $Baseline).Path
$revision = (& git -C $source rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Cannot determine source commit.' }
if (@(& git -C $source status --porcelain).Count) { throw 'Commit source/configuration changes before packaging.' }
$folders = @('AnomalyModel','ImpactModel','TrainingRuntime','Notices')
$files = @('EnvironmentSetup.exe','DeviceCheck.exe','msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll','diagnostics.enabled')
$dependencies = @()
foreach ($name in ($folders + $files)) {
    $path = Join-Path $Baseline $name
    if (!(Test-Path -LiteralPath $path)) { throw "Missing runtime dependency: $name" }
    if (Test-Path -LiteralPath $path -PathType Container) { $dependencies += @(Get-ChildItem -LiteralPath $path -File -Recurse) }
    else { $dependencies += Get-Item -LiteralPath $path }
}
foreach ($file in $dependencies) {
    # Models/native modules/licenses only; never copy samples, logs or customer settings.
    if ($file.Extension -in @('.tdms','.csv','.xlsx','.log','.py','.pyc','.cs','.zip') -or $file.Name -eq 'settings.xml') {
        throw "Unexpected file in runtime allowlist: $($file.FullName)"
    }
}
$build = Join-Path $source ('build\stability_v69\publish_' + (Get-Date -Format 'yyyyMMdd_HHmmss'))
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:DisableDetrForComparison=false -p:Version=69.0.0 -p:SourceRevisionId=$revision -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
$release = Join-Path $PublishRoot ((Get-Date -Format 'yyyyMMdd_HHmmss') + '_v69_稳定算法对照版')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in $folders) { Copy-Item -LiteralPath (Join-Path $Baseline $folder) -Destination $release -Recurse }
foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $Baseline $file) -Destination $release }
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
foreach ($file in $dependencies) {
    $relative = $file.FullName.Substring($Baseline.TrimEnd('\','/').Length).TrimStart('\','/')
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $release $relative)).Hash) {
        throw "Runtime hash mismatch: $relative"
    }
}
$instructions = @"
V69 稳定算法对照版（基于 master / V65）
源码提交：$revision

与V65相比，运行功能仅更换稳定判定算法及相应状态文字，标题和文件版本用于区分成品。
每0.3秒判断一次，三个0.1秒窗取带符号中位数；两段相邻斜率绝对值均不超过0.1g/s，各窗中位数绝对值及RMS均不超过0.3g。
保留原采集、推理、实时听音、低幅值拦截、运动流程和12秒判稳超时。
不含静止批量验证、额外计时字段或低幅值豁免。

完整复制本目录到客户电脑的新目录，沿用现场settings.xml并核对参数。不要仅复制exe。
Windows x64；沿用V65的采集卡和运动控制驱动、64位Python3.10及既有模型依赖。
本包不携带客户配置、采集数据或训练集。双模型及运行资源与V65按哈希核对一致。
与V65对比时保持硬件、配置、采集时长、实时听音和波形开关一致。
离线启动检查不代表真机验收，真实设备时序和节拍需现场验证。
"@
Set-Content -LiteralPath (Join-Path $release '版本说明.txt') -Encoding utf8 -Value $instructions
Set-Content -LiteralPath (Join-Path $source 'build\stability_v69\release_path.txt') -Encoding utf8 -Value $release
Write-Output "RELEASE_PATH=$release"
Write-Output "RUNTIME_FILES_VERIFIED=$($dependencies.Count)"
