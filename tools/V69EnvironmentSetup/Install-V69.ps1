param(
    [string]$AppDirectory = (Split-Path $PSScriptRoot -Parent),
    [string]$RuntimeRoot = (Join-Path $env:LOCALAPPDATA 'JieheMotor\V69Runtime'),
    [string]$PythonExe,
    [ValidateSet('Auto','CPU','CUDA128')][string]$Accelerator = 'Auto',
    [switch]$CheckOnly,
    [switch]$Launch,
    [switch]$Offline,
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
$script:GpuValidationFailed = $false

function Quote-NativeArgument([string]$Value) {
    # Windows CommandLineToArgvW escaping; never invoke a shell with joined input.
    return '"' + ([regex]::Replace(([regex]::Replace($Value, '(\\*)"', '$1$1\"')), '(\\+)$', '$1$1')) + '"'
}

function Invoke-Native([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 300) {
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $File
    $info.Arguments = (($Arguments | ForEach-Object { Quote-NativeArgument $_ }) -join ' ')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    $info.EnvironmentVariables['PYTHONUTF8'] = '1'
    $info.EnvironmentVariables['PYTHONIOENCODING'] = 'utf-8'
    $info.EnvironmentVariables['PYTHONNOUSERSITE'] = '1'
    $info.EnvironmentVariables.Remove('PYTHONHOME')
    $info.EnvironmentVariables.Remove('PYTHONPATH')
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    try {
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while (!$process.WaitForExit(1000)) {
            if ($watch.Elapsed.TotalSeconds -gt $TimeoutSeconds) { throw "进程超时：$File" }
            Write-Progress -Activity '正在安装或校验环境，请勿关闭窗口' -Status ("已等待 {0:N0} 秒" -f $watch.Elapsed.TotalSeconds)
        }
        [pscustomobject]@{ Code=$process.ExitCode; Output=$stdout.Result; Error=$stderr.Result }
    } finally {
        Write-Progress -Activity '正在安装或校验环境，请勿关闭窗口' -Completed
        try {
            if (!$process.HasExited) {
                # Windows venv launchers can spawn another python.exe: terminate the owned tree.
                $stopper = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\taskkill.exe') -ArgumentList @('/PID', [string]$process.Id, '/T', '/F') -WindowStyle Hidden -Wait -PassThru
                if (!$process.HasExited) { $process.Kill() }
                [void]$process.WaitForExit(10000)
            }
        } catch {}
        $process.Dispose()
    }
}

function Invoke-Checked([string]$File, [string[]]$Arguments, [int]$TimeoutSeconds = 300) {
    $result = Invoke-Native $File $Arguments $TimeoutSeconds
    if ($result.Output) { Write-Host $result.Output }
    if ($result.Error) { Write-Host $result.Error }
    if ($result.Code -ne 0) { throw "命令执行失败，退出码 $($result.Code)：$File" }
}

function Test-Python310([string]$Path) {
    if (!$Path -or !(Test-Path -LiteralPath $Path -PathType Leaf) -or $Path -match '\\WindowsApps\\') { return $false }
    try {
        $result = Invoke-Native $Path @('-c', "import sys,struct; sys.exit(0 if sys.version_info[:2]==(3,10) and struct.calcsize('P')==8 else 1)") 20
        return $result.Code -eq 0
    } catch { return $false }
}

function Find-Python310([string]$Explicit) {
    if ($Explicit) {
        if (!(Test-Python310 $Explicit)) { throw '指定的 Python 必须是可运行的 64 位 Python 3.10。' }
        return (Resolve-Path -LiteralPath $Explicit).Path
    }
    $candidates = @((Join-Path $env:LOCALAPPDATA 'Programs\Python\Python310\python.exe'), (Join-Path $env:ProgramFiles 'Python310\python.exe'))
    foreach ($key in @('HKCU:\Software\Python\PythonCore\3.10\InstallPath','HKLM:\Software\Python\PythonCore\3.10\InstallPath')) {
        if (Test-Path $key) { $candidates += Join-Path ((Get-Item $key).GetValue('')) 'python.exe' }
    }
    $candidates += @(Get-Command python.exe -All -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    foreach ($path in ($candidates | Select-Object -Unique)) { if (Test-Python310 $path) { return $path } }
    return $null
}

function Get-Acceleration([string]$Requested, [string]$NvidiaOutput) {
    if ($Requested -eq 'CPU') { return 'cpu' }
    $supported = $false
    if ($NvidiaOutput -match 'CUDA Version:\s*(\d+\.\d+)') { $supported = [version]$Matches[1] -ge [version]'12.8' }
    if ($Requested -eq 'CUDA128' -and !$supported) { throw '未检测到支持 CUDA 12.8 的 NVIDIA 驱动。请更新显卡驱动或选择 CPU。' }
    if ($supported) { return 'cu128' }
    return 'cpu'
}

function Get-NvidiaStatus {
    $candidates = @((Join-Path $env:SystemRoot 'System32\nvidia-smi.exe'), (Join-Path $env:ProgramFiles 'NVIDIA Corporation\NVSMI\nvidia-smi.exe'))
    $candidates += @(Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    foreach ($candidate in ($candidates | Select-Object -Unique)) {
        if (Test-Path -LiteralPath $candidate) {
            try { $r = Invoke-Native $candidate @() 20; if ($r.Code -eq 0) { return $r.Output } } catch {}
        }
    }
    return ''
}

function Get-SignedDownload([string]$Url, [string]$Destination, [string]$Publisher) {
    if (!(Test-Path -LiteralPath $Destination)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $part = $Destination + '.part'
        for ($attempt=1; $attempt -le 3; $attempt++) {
            try {
                Invoke-WebRequest -Uri $Url -OutFile $part -UseBasicParsing -TimeoutSec 180
                Move-Item -LiteralPath $part -Destination $Destination -Force
                break
            } catch { if ($attempt -eq 3) { throw }; Write-Host "下载中断，正在重试（$attempt/3）……" }
        }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $Destination
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or $signature.SignerCertificate.Subject -notmatch $Publisher) {
        throw "安装文件签名校验失败，请联系支持人员检查：$Destination"
    }
    Write-Host "安装文件签名已验证：$($signature.SignerCertificate.Subject)"
}

function Assert-Package([string]$Directory) {
    foreach ($name in @('MotorInspection.exe','AnomalyModel\index_runtime.cp310-win_amd64.pyd','AnomalyModel\models\model.joblib','ImpactModel\inspection_runtime.cp310-win_amd64.pyd','ImpactModel\models\model.pth','TrainingRuntime\training_runtime.cp310-win_amd64.pyd','TrainingRuntime\models\model.joblib')) {
        if (!(Test-Path -LiteralPath (Join-Path $Directory $name) -PathType Leaf)) { throw "发布目录不完整：缺少 $name。请将安装包内容解压到 V69 的 MotorInspection.exe 所在目录。" }
    }
    $version = (Get-Item -LiteralPath (Join-Path $Directory 'MotorInspection.exe')).VersionInfo.FileMajorPart
    if ($version -ne 69) { throw '此安装脚本仅适用于 V69，请核对主程序版本。' }
}

function Test-PackageHash([string]$Path, [string]$ExpectedBase64) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $expected = ([BitConverter]::ToString([Convert]::FromBase64String($ExpectedBase64))).Replace('-','')
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA512).Hash -eq $expected
}

function Expand-CheckedZip([string]$Archive, [string]$Directory) {
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    $root = [IO.Path]::GetFullPath($Directory).TrimEnd('\') + '\'
    $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        # Validate every entry before writing any files, including drive/ADS paths.
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('/','\')
            $target = [IO.Path]::GetFullPath((Join-Path $root $name))
            if ($name.Contains(':') -or [IO.Path]::IsPathRooted($name) -or !$target.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)) {
                throw "运行包包含不安全的文件路径：$name"
            }
        }
    } finally { $zip.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive,$Directory)
}

function Get-PortablePython([string]$Root, [string]$Cache) {
    # CPython's official NuGet x64 distribution includes ensurepip and venv.
    # Pin the immutable package, avoiding Windows Installer and registry conflicts.
    $hash = 'I6YAwLtkdpiALaZ5IA/0TAj02CuTnhCZM2gaWfn13TDSyvPuCRGKl1mAGbbk0HvXn/3qITlAWjebwKslkXj5UA=='
    $archive = Join-Path $Cache 'python.3.10.11.nupkg'
    $directory = Join-Path $Root 'python-3.10.11-nuget'
    $python = Join-Path $directory 'tools\python.exe'
    $marker = Join-Path $directory 'v69-bootstrap-complete.txt'
    if ((Test-Path -LiteralPath $marker) -and (Test-Python310 $python)) { return $python }
    New-Item -ItemType Directory -Path $Root,$Cache -Force | Out-Null
    $bundled = Join-Path $PSScriptRoot 'packages\python.3.10.11.nupkg'
    if (!(Test-PackageHash $archive $hash) -and (Test-Path -LiteralPath $bundled)) {
        if (!(Test-PackageHash $bundled $hash)) { throw '随包 Python 运行文件损坏，请重新解压修正版安装包。' }
        Copy-Item -LiteralPath $bundled -Destination $archive -Force
    }
    if (!(Test-PackageHash $archive $hash)) {
        Write-Host '下载 Python 3.10.11 x64 官方运行包（约 16 MB，无需运行 Python 系统安装程序）……'
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $part = $archive + '.part'
        $ProgressPreference = 'SilentlyContinue'
        for ($attempt=1; $attempt -le 3; $attempt++) {
            try {
                Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/python/3.10.11/python.3.10.11.nupkg' -OutFile $part -UseBasicParsing -TimeoutSec 1200
                if (!(Test-PackageHash $part $hash)) { throw 'Python 运行包 SHA512 校验失败。' }
                Move-Item -LiteralPath $part -Destination $archive -Force
                break
            } catch { if ($attempt -eq 3) { throw }; Write-Host "运行包下载未完成，正在重试（$attempt/3）……" }
        }
    }
    Write-Host 'Python 官方运行包 SHA512 校验通过，正在解压……'
    # A fresh staging directory makes interrupted extraction safe to retry.
    $stage = Join-Path $Root ('python-stage-' + [Guid]::NewGuid().ToString('N'))
    Expand-CheckedZip $archive $stage
    $stagedPython = Join-Path $stage 'tools\python.exe'
    $signature = Get-AuthenticodeSignature -LiteralPath $stagedPython
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or $signature.SignerCertificate.Subject -notmatch 'O=Python Software Foundation') {
        throw "Python 可执行文件签名校验失败：$stagedPython"
    }
    if (!(Test-Python310 $stagedPython)) { throw '解压后的 Python 3.10 x64 无法运行。' }
    Invoke-Checked $stagedPython @('-m','ensurepip','--version') 60
    $resolvedRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    foreach ($path in @($directory,$stage)) {
        if (![IO.Path]::GetFullPath($path).StartsWith($resolvedRoot,[StringComparison]::OrdinalIgnoreCase)) { throw '运行目录超出预期范围。' }
    }
    if (Test-Path -LiteralPath $directory) {
        # Preserve incomplete files for diagnosis; both destinations stay in Root.
        $backup = Join-Path $Root ('python-incomplete-' + [Guid]::NewGuid().ToString('N'))
        if (![IO.Path]::GetFullPath($backup).StartsWith($resolvedRoot,[StringComparison]::OrdinalIgnoreCase)) { throw '备份目录超出预期范围。' }
        Move-Item -LiteralPath $directory -Destination $backup
    }
    Move-Item -LiteralPath $stage -Destination $directory
    [IO.File]::WriteAllText($marker,$hash)
    return $python
}

function Start-V69([string]$Directory, [string]$Config, [bool]$OfflineMode) {
    Assert-Package $Directory
    if (!(Test-Path -LiteralPath $Config)) { throw '请先运行“一键安装V69环境.bat”，安装成功后再启动。' }
    $saved = Get-Content -LiteralPath $Config -Raw -Encoding UTF8 | ConvertFrom-Json
    if (!(Test-Python310 $saved.python)) { throw '专用环境已失效，请重新运行环境安装脚本。' }
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = Join-Path $Directory 'MotorInspection.exe'
    $info.WorkingDirectory = $Directory
    $info.UseShellExecute = $false
    $info.EnvironmentVariables['PATH'] = (Split-Path $saved.python -Parent) + ';' + $env:PATH
    $info.EnvironmentVariables['BRC_DETR_PYTHON'] = $saved.python
    $info.EnvironmentVariables['PYTHONNOUSERSITE'] = '1'
    $info.EnvironmentVariables.Remove('PYTHONHOME')
    $info.EnvironmentVariables.Remove('PYTHONPATH')
    if ($OfflineMode) { $info.Arguments = '--offline' }
    $appProcess = [Diagnostics.Process]::Start($info)
    Write-Host "V69 已启动，PID=$($appProcess.Id)"
    $appProcess.Dispose()
}

function Install-V69Environment {
    if (![Environment]::Is64BitOperatingSystem -or ![Environment]::Is64BitProcess -or [Environment]::OSVersion.Version.Major -lt 10) { throw '需要 Windows 10/11 x64 和 64 位 PowerShell。' }
    Assert-Package $AppDirectory
    $config = Join-Path $PSScriptRoot 'runtime-location.json'
    if ($Launch) { Start-V69 $AppDirectory $config ([bool]$Offline); return }
    $target = [IO.Path]::GetFullPath((Join-Path $AppDirectory 'MotorInspection.exe'))
    $running = @(Get-CimInstance Win32_Process -Filter "Name='MotorInspection.exe'" | Where-Object { $_.ExecutablePath -eq $target })
    if ($running.Count -gt 0) { throw '请先关闭此目录中的 V69 软件，再进行环境安装或检查。' }
    $nvidia = Get-NvidiaStatus
    $mode = Get-Acceleration $Accelerator $nvidia
    $venv = Join-Path $RuntimeRoot ('env-' + $mode)
    $python = Join-Path $venv 'Scripts\python.exe'
    if ($CheckOnly) {
        if (Test-Path -LiteralPath $config) { $saved = Get-Content -LiteralPath $config -Raw -Encoding UTF8 | ConvertFrom-Json; $python = $saved.python; $mode = $saved.accelerator }
        if (!(Test-Python310 $python)) { throw '尚未安装可用的专用环境，请先运行安装入口。' }
        Invoke-Checked $python @((Join-Path $PSScriptRoot 'verify_runtime.py'),'--app',$AppDirectory,'--accelerator',$mode) 360
        return
    }
    New-Item -ItemType Directory -Path $RuntimeRoot -Force | Out-Null
    $cache = Join-Path $RuntimeRoot 'downloads'
    $logs = Join-Path $RuntimeRoot 'logs'
    New-Item -ItemType Directory -Path $cache,$logs -Force | Out-Null
    $log = Join-Path $logs ('install_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.log')
    Start-Transcript -LiteralPath $log -Force | Out-Null
    try {
        Write-Host "环境安装日志：$log"
        Write-Host "推理环境：$mode（自动检测 NVIDIA 驱动；不安装或更新显卡驱动）"
        if ($nvidia -match 'Driver Version:[^\r\n]+') { Write-Host $Matches[0] }
        $vcDll = Join-Path $env:SystemRoot 'System32\msvcp140.dll'
        if (!(Test-Path -LiteralPath $vcDll) -or [version](Get-Item -LiteralPath $vcDll).VersionInfo.FileVersion -lt [version]'14.44.0.0' -or !(Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\vcruntime140_1.dll'))) {
            Write-Host '安装微软 VC++ x64 运行库，系统可能要求管理员确认。'
            $vc = Join-Path $cache 'vc_redist.x64.exe'
            Get-SignedDownload 'https://aka.ms/vc14/vc_redist.x64.exe' $vc 'O=Microsoft Corporation'
            $process = Start-Process -FilePath $vc -ArgumentList '/install /quiet /norestart' -Verb RunAs -WindowStyle Hidden -Wait -PassThru
            if ($process.ExitCode -notin @(0,3010)) { throw "VC++ 运行库安装失败：$($process.ExitCode)" }
            if ($process.ExitCode -eq 3010) { Write-Host 'VC++ 运行库提示需要重启；如后续校验失败，请重启后重试。' }
        }
        if (!(Test-Python310 $python)) {
            if ($PythonExe) { $basePython = Find-Python310 $PythonExe }
            else { $basePython = Get-PortablePython $RuntimeRoot $cache }
            Write-Host "基础 Python：$basePython"
            Write-Host '创建 V69 专用环境……'
            Invoke-Checked $basePython @('-m','venv',$venv) 180
        }
        Invoke-Checked $python @('-m','ensurepip','--upgrade') 180
        Write-Host '安装模型依赖（下载耗时取决于网络；完成后可重复运行校验）……'
        $indexes = @('https://mirrors.tuna.tsinghua.edu.cn/pypi/web/simple','https://pypi.org/simple')
        for ($indexNumber=0; $indexNumber -lt $indexes.Count; $indexNumber++) {
            try {
                $pipOptions = @('-m','pip','--isolated','install','--disable-pip-version-check','--timeout','60','--retries','2','--index-url',$indexes[$indexNumber])
                Invoke-Checked $python ($pipOptions + @('pip==26.1.2')) 600
                # nptdms 1.10.0 is pure Python and only provides a source distribution.
                Invoke-Checked $python ($pipOptions + @('--only-binary=:all:','--no-binary=nptdms','-r',(Join-Path $PSScriptRoot 'requirements-v69.txt'))) 2700
                break
            } catch {
                if ($indexNumber -eq $indexes.Count-1) { throw }
                Write-Host '镜像安装未完成，改用 PyPI 官方源重试。'
            }
        }
        $torchVersion = '2.11.0+' + $mode
        $visionVersion = '0.26.0+' + $mode
        Invoke-Checked $python @('-m','pip','--isolated','install','--disable-pip-version-check','--timeout','90','--retries','3','--only-binary=:all:','--index-url',('https://download.pytorch.org/whl/'+$mode),('torch=='+$torchVersion),('torchvision=='+$visionVersion)) 3600
        Invoke-Checked $python @('-m','pip','check') 120
        Write-Host '校验依赖，并实际加载两个模型（不连接采集卡和运动控制卡）……'
        try {
            Invoke-Checked $python @((Join-Path $PSScriptRoot 'verify_runtime.py'),'--app',$AppDirectory,'--accelerator',$mode) 360
        } catch {
            if ($mode -eq 'cu128' -and $Accelerator -eq 'Auto') { $script:GpuValidationFailed = $true }
            throw
        }
        # Only publish the selected environment after all validation succeeds.
        $settings = @{python=$python;accelerator=$mode;installed=(Get-Date -Format o)} | ConvertTo-Json
        [IO.File]::WriteAllText(($config+'.tmp'),$settings,(New-Object Text.UTF8Encoding($false)))
        Move-Item -LiteralPath ($config+'.tmp') -Destination $config -Force
        Write-Host '安装与模型预热检查通过。以后请双击“启动V69.bat”，自动使用专用环境。' -ForegroundColor Green
        Write-Host '未修改系统 PATH、现场 settings.xml 或 V69 主程序。设备网络及驱动需另外检查。'
    } catch {
        Write-Host ("安装失败详情：" + $_.Exception.ToString())
        Write-Host $_.ScriptStackTrace
        throw
    } finally { Stop-Transcript | Out-Null }
}

function Invoke-SetupWithFallback {
    $script:GpuValidationFailed = $false
    try { Install-V69Environment }
    catch {
        if (!$script:GpuValidationFailed) { throw }
        Write-Host ('GPU 运行校验未通过，自动改用 CPU 环境。原因：' + $_.Exception.Message)
        $Accelerator = 'CPU'
        $script:GpuValidationFailed = $false
        Install-V69Environment
    }
}

if (!$LibraryOnly) {
    try { Invoke-SetupWithFallback; exit 0 }
    catch { Write-Host ("安装/检查未完成：" + $_.Exception.Message) -ForegroundColor Red; Write-Host ("日志目录：" + (Join-Path $RuntimeRoot 'logs')); exit 1 }
}
