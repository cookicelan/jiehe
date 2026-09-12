param([Parameter(Mandatory=$true)][string]$Dotnet, [switch]$StageOnly)
$ErrorActionPreference = 'Stop'
$source = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$project = Split-Path (Split-Path $source -Parent) -Parent
$baseline = Join-Path $project 'publish\20260905_180510_v54_双向波形与突变异音检测'
$stage = Join-Path $source 'build\native_v55\package'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$mapping = @{index='AnomalyModel'; inspection='ImpactModel'; training='TrainingRuntime'}
foreach ($kind in @('index','inspection','training')) {
    $folder = Join-Path $stage $mapping[$kind]
    New-Item -ItemType Directory -Path (Join-Path $folder 'models') -Force | Out-Null
    $binary = @(Get-ChildItem -LiteralPath (Join-Path $source "build\native_v55\$kind\binary") -Filter "$($kind)_runtime*.pyd")
    if ($binary.Count -ne 1) { throw "Expected exactly one native component: $kind" }
    Copy-Item -LiteralPath $binary[0].FullName -Destination $folder
}
$weight = Join-Path $baseline 'DETR_R101_20260905\models\best_epoch_weights.pth'
$indexModel = Join-Path $baseline '84_TDMS_ch1_正反转六段阈值_便携推理包_V5_时域增强\models\tdms_ch1_pair_six_band_svm.joblib'
$trainingModel = Join-Path $baseline 'TrainingPipeline\models\tdms_ch1_pair_six_band_svm.joblib'
Copy-Item -LiteralPath $weight -Destination (Join-Path $stage 'ImpactModel\models\model.pth')
Copy-Item -LiteralPath $indexModel -Destination (Join-Path $stage 'AnomalyModel\models\model.joblib')
Copy-Item -LiteralPath $trainingModel -Destination (Join-Path $stage 'TrainingRuntime\models\model.joblib')
foreach ($pair in @(@($weight,'ImpactModel\models\model.pth'), @($indexModel,'AnomalyModel\models\model.joblib'), @($trainingModel,'TrainingRuntime\models\model.joblib'))) {
    if ((Get-FileHash -LiteralPath $pair[0]).Hash -ne (Get-FileHash -LiteralPath (Join-Path $stage $pair[1])).Hash) { throw 'Model content changed.' }
}
if ($StageOnly) { Write-Output "PACKAGE_PATH=$stage"; return }
$build = Join-Path $source 'build\publish_v55'
& $Dotnet publish (Join-Path $source 'BRCDAQdemo.Avalonia\BRCDAQdemo.Avalonia.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $build
if ($LASTEXITCODE -ne 0) { throw 'Application build failed.' }
$release = Join-Path $project ('publish\' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '_v55_业务命名与运行组件封装')
New-Item -ItemType Directory -Path $release | Out-Null
foreach ($folder in $mapping.Values) { Copy-Item -LiteralPath (Join-Path $stage $folder) -Destination $release -Recurse }
Copy-Item -LiteralPath (Join-Path $build 'BRCDAQdemo.Avalonia.exe') -Destination (Join-Path $release 'MotorInspection.exe')
Copy-Item -LiteralPath (Join-Path $source 'build\native_v55\EnvironmentSetup.exe') -Destination $release
Copy-Item -LiteralPath (Join-Path $baseline 'MotionDllCheck.exe') -Destination (Join-Path $release 'DeviceCheck.exe')
foreach ($name in @('msvcp100.dll','msvcr100.dll','zauxdll.dll','zmotion.dll')) { Copy-Item -LiteralPath (Join-Path $baseline $name) -Destination $release }
New-Item -ItemType Directory -Path (Join-Path $release 'Notices') | Out-Null
Copy-Item -LiteralPath (Join-Path $baseline 'DETR_R101_20260905\LICENSE-DETR.txt') -Destination (Join-Path $release 'Notices\ComponentLicense.txt')
$licenses = & python -c 'import importlib.metadata as m; d=m.distribution("Nuitka"); print(next(str(d.locate_file(p).parent) for p in d.files if str(p).endswith("licenses/LICENSE-RUNTIME.txt")))'
foreach ($item in @(@('LICENSE-RUNTIME.txt','RuntimeLicense.txt'), @('LICENSE.txt','CompilerLicense.txt'), @('NOTICE.txt','RuntimeNotice.txt'))) {
    Copy-Item -LiteralPath (Join-Path $licenses $item[0]) -Destination (Join-Path $release ('Notices\' + $item[1]))
}
Set-Content -LiteralPath (Join-Path $release 'README.txt') -Encoding utf8 -Value @'
电机检测软件 V55

启动：完整复制本文件夹，关闭旧版后双击 MotorInspection.exe。
程序启动会自动连接设备并允许真实输出，请先确认现场安全。
离线检查：MotorInspection.exe --offline，不连接硬件。

EnvironmentSetup.exe：检查或安装运行环境。需要64位 Python 3.10。
已有正常运行环境不必重新安装；环境检查工具不会直接替换可用的检测加速组件。
DeviceCheck.exe：设备连接诊断。
AnomalyModel：异常指数模型及运行组件。
ImpactModel：突变异音检测模型及运行组件。
TrainingRuntime：训练与模型校验组件。
Notices：第三方许可声明，必须随软件完整保留。
系统和设备配套DLL请勿更名或删除。

本版继续使用20260905指定的突变异音模型，模型文件只是改名，内容没有更换。
异常指数模型、训练算法及分级标准不变。
请勿将旧版组件混入本目录。无需复制旧版说明文件、日志、源码或安装脚本。
组件适用于64位Python 3.10；不包含完整运行环境，首次部署可运行环境检查工具。
'@
Set-Content -LiteralPath (Join-Path $release 'changelog.txt') -Encoding utf8 -Value @'
V55
- 文件夹和自有组件改用业务或中性名称。
- 自有推理和训练模块编译为原生组件，不再发布明文源码或散落字节码。
- 安装脚本改为环境检查程序，不再引用已经删除的旧图像组件。
- 模型文件改为通用名称，内容与上一版保持一致。
- 训练导出的推理包沿用编译组件，不生成明文源码。
- 内部开发路径、技术验证报告、开发日志不再放入客户发布目录。
- 第三方许可及硬件运行库保留。
'@
$bad = @(Get-ChildItem -LiteralPath $release -Recurse -File | Where-Object { $_.Extension -in @('.py','.pyc','.pyo','.pyi','.cs','.c','.h','.cpp','.pdb','.map','.bat','.ps1') })
if ($bad.Count) { throw ('Unexpected source/script files: ' + ($bad.Name -join ', ')) }
$badNames = @(Get-ChildItem -LiteralPath $release -Recurse | Where-Object { $_.Name -match 'DETR|R101|ResNet|SVM|six_band|transformer|backbone|固定矩阵|时域增强' })
if ($badNames.Count) { throw ('Technical filenames: ' + ($badNames.Name -join ', ')) }
Write-Output "RELEASE_PATH=$release"
