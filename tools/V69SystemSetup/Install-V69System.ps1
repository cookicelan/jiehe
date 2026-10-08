param(
    [string]$PythonExe,
    [string]$AppDirectory,
    [string]$WorkRoot = (Join-Path $env:LOCALAPPDATA 'JieheMotor\V69SystemInstall'),
    [ValidateSet('Auto','CPU','CUDA128')][string]$Accelerator = 'Auto',
    [switch]$CheckOnly,
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
$script:PythonNeedsElevation = $false
$script:InstallLogs = $null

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
        $result = Invoke-Native $Path @('-c', "import sys,struct; sys.exit(0 if sys.version_info[:2]==(3,10) and struct.calcsize('P')==8 and sys.prefix==sys.base_prefix else 1)") 20
        return $result.Code -eq 0
    } catch { return $false }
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

function Find-SystemPython310([string]$Explicit) {
    if ($Explicit) {
        if (!(Test-Python310 $Explicit) -or $Explicit -match '\\JieheMotor\\V69Runtime\\') { throw '需要已安装的 Python 3.10 x64，不能指定虚拟环境或旧专用运行包。' }
        return (Resolve-Path -LiteralPath $Explicit).Path
    }
    $candidates = @((Join-Path $env:LOCALAPPDATA 'Programs\Python\Python310\python.exe'), (Join-Path $env:ProgramFiles 'Python310\python.exe'))
    foreach ($hive in @('HKCU:','HKLM:')) {
        foreach ($tag in @('3.10','3.10-64')) {
            $key = "$hive\Software\Python\PythonCore\$tag\InstallPath"
            if (Test-Path $key) {
                $location = (Get-Item $key).GetValue('')
                if ($location) { $candidates += Join-Path $location 'python.exe' }
            }
        }
    }
    $launcher = Get-Command py.exe -ErrorAction SilentlyContinue
    if ($launcher) {
        try {
            $r = Invoke-Native $launcher.Source @('-3.10','-c','import sys; print(sys.executable)') 30
            if ($r.Code -eq 0) { $candidates += $r.Output.Trim() }
        } catch {}
    }
    $candidates += @(Get-Command python.exe -All -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    foreach ($path in ($candidates | Select-Object -Unique)) {
        if ($path -notmatch '\\JieheMotor\\V69Runtime\\' -and (Test-Python310 $path)) { return $path }
    }
    return $null
}

function Ensure-SystemPython([string]$Explicit, [string]$Cache, [string]$Logs) {
    $found = Find-SystemPython310 $Explicit
    if ($found) { Write-Host "使用已经安装的 Python：$found"; return $found }
    Write-Host '未找到 Python 3.10 x64，正在下载安装 Python 3.10.11……'
    $installer = Join-Path $Cache 'python-3.10.11-amd64.exe'
    Get-SignedDownload 'https://www.python.org/ftp/python/3.10.11/python-3.10.11-amd64.exe' $installer 'O=Python Software Foundation'
    $details = Join-Path $Logs ('python_setup_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.log')
    # Use the official registered per-user installation, with a complete pip/stdlib.
    # PATH is configured only after dependencies pass validation.
    $installerArguments = @('/quiet','/log',$details,'InstallAllUsers=0','PrependPath=0','Include_launcher=0','Include_pip=1','Include_lib=1','Include_exe=1','Include_test=0','Include_doc=0')
    $r = Invoke-Native $installer $installerArguments 900
    if ($r.Code -notin @(0,3010)) { throw "Python 安装失败，退出码 $($r.Code)。详细安装日志：$details。请保留该日志；不会改用虚拟环境。" }
    $found = Find-SystemPython310 $null
    if (!$found) { throw "安装后仍未找到 Python 3.10 x64。请检查 $details；若安装提示重启，请重启后重试。" }
    return $found
}

function Get-PathWithPythonFirst([string]$Current, [string]$Directory) {
    if (!$Directory -or $Directory.Contains(';')) { throw 'Python 安装路径为空或包含分号，无法配置 PATH。' }
    $prefix = @($Directory.TrimEnd('\'), (Join-Path $Directory 'Scripts'))
    $rest = @($Current -split ';' | Where-Object {
        $entry = $_.Trim().Trim('"').TrimEnd('\')
        $entry -and $entry -ine $prefix[0] -and $entry -ine $prefix[1]
    })
    return ($prefix + $rest) -join ';'
}

function Find-PythonOnPath([string]$Value) {
    foreach ($entry in ($Value -split ';')) {
        $entry = [Environment]::ExpandEnvironmentVariables($entry.Trim().Trim('"'))
        if (!$entry) { continue }
        $candidate = Join-Path $entry 'python.exe'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return [IO.Path]::GetFullPath($candidate) }
    }
    return $null
}

function Invoke-ElevatedCode([string]$Code) {
    $worker = Join-Path $script:InstallLogs ('admin_worker_' + [Guid]::NewGuid().ToString('N') + '.ps1')
    [IO.File]::WriteAllText($worker,$Code,(New-Object Text.UTF8Encoding($true)))
    $shell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = '-NoLogo -NoProfile -ExecutionPolicy Bypass -File ' + (Quote-NativeArgument $worker)
    $process = Start-Process -FilePath $shell -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "管理员操作未完成，退出码 $($process.ExitCode)。" }
}

function Invoke-SystemPython([string]$Python, [string[]]$Arguments, [int]$TimeoutSeconds = 300) {
    if (!$script:PythonNeedsElevation) { Invoke-Checked $Python $Arguments $TimeoutSeconds; return }
    $log = Join-Path $script:InstallLogs ('pip_admin_' + [Guid]::NewGuid().ToString('N') + '.log')
    $payload = @{ python=$Python; arguments=$Arguments; log=$log; setup=(Join-Path $PSScriptRoot 'Install-V69System.ps1'); timeout=$TimeoutSeconds } | ConvertTo-Json -Compress
    $data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($payload))
    $code = @'
$ErrorActionPreference='Stop'
$d=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DATA__')) | ConvertFrom-Json
$env:PYTHONUTF8='1'; $env:PYTHONIOENCODING='utf-8'
$arguments=@($d.arguments)
$transcribing=$false
try {
    . $d.setup -LibraryOnly
    Start-Transcript -LiteralPath $d.log -Force | Out-Null
    $transcribing=$true
    Invoke-Checked $d.python $arguments ([int]$d.timeout)
    exit 0
} catch { Write-Host $_.Exception.ToString(); exit 1 }
finally { if ($transcribing) { Stop-Transcript | Out-Null } }
'@
    try { Invoke-ElevatedCode ($code.Replace('__DATA__',$data)) }
    finally { if (Test-Path -LiteralPath $log) { Write-Host (Get-Content -LiteralPath $log -Raw) } }
}

function Test-SitePackagesWritable([string]$Python) {
    $r = Invoke-Native $Python @('-c',"import sysconfig; print(sysconfig.get_path('purelib'))") 30
    if ($r.Code -ne 0) { throw '无法定位已安装 Python 的库目录。' }
    $site = $r.Output.Trim()
    $probe = Join-Path $site ('v69-write-probe-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        New-Item -ItemType Directory -Path $site -Force | Out-Null
        [IO.File]::WriteAllText($probe,'probe')
        return $true
    } catch [UnauthorizedAccessException] { return $false }
    finally { if (Test-Path -LiteralPath $probe) { Remove-Item -LiteralPath $probe } }
}

function Install-SystemDependencies([string]$Python, [string]$Mode) {
    Invoke-SystemPython $Python @('-m','ensurepip','--upgrade') 180
    $indexes = @('https://mirrors.tuna.tsinghua.edu.cn/pypi/web/simple','https://pypi.org/simple')
    for ($i=0; $i -lt $indexes.Count; $i++) {
        try {
            $options = @('-m','pip','--isolated','install','--no-user','--disable-pip-version-check','--timeout','60','--retries','2','--index-url',$indexes[$i])
            Invoke-SystemPython $Python ($options + @('pip==26.1.2')) 600
            Invoke-SystemPython $Python ($options + @('--only-binary=:all:','--no-binary=nptdms','-r',(Join-Path $PSScriptRoot 'requirements-v69.txt'))) 2700
            break
        } catch { if ($i -eq $indexes.Count-1) { throw }; Write-Host '镜像安装未完成，改用 PyPI 官方源重试。' }
    }
    Invoke-SystemPython $Python @('-m','pip','--isolated','install','--no-user','--disable-pip-version-check','--timeout','90','--retries','3','--only-binary=:all:','--index-url',('https://download.pytorch.org/whl/'+$Mode),('torch==2.11.0+'+$Mode),('torchvision==0.26.0+'+$Mode)) 3600
    Invoke-Checked $Python @('-m','pip','check') 120
}

function Verify-SystemRuntime([string]$Python, [string]$Mode, [string]$Directory) {
    $arguments = @((Join-Path $PSScriptRoot 'verify_runtime.py'),'--accelerator',$Mode)
    if ($Directory) { $arguments += @('--app',$Directory) }
    Invoke-Checked $Python $arguments 360
}

function Get-PersistentVariable([string]$Name, [string]$Scope) {
    return [Environment]::GetEnvironmentVariable($Name,$Scope)
}

function Set-PersistentVariable([string]$Name, [string]$Value, [string]$Scope) {
    [Environment]::SetEnvironmentVariable($Name,$Value,$Scope)
}

function Set-PersistentPython([string]$Python, [string]$Logs) {
    $directory = Split-Path $Python -Parent
    $machine = Get-PersistentVariable 'Path' 'Machine'
    $user = Get-PersistentVariable 'Path' 'User'
    $previous = Get-PersistentVariable 'BRC_DETR_PYTHON' 'User'
    $backup = @{ machinePath=$machine; userPath=$user; brcDetrPython=$previous; python=$Python } | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $Logs ('path_backup_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.json')),$backup,(New-Object Text.UTF8Encoding($false)))
    $firstMachinePython = Find-PythonOnPath $machine
    if ($firstMachinePython -and $firstMachinePython -ine $Python) {
        Write-Host '系统 PATH 中存在另一个 Python，将请求管理员权限调整 Python 的搜索顺序。'
        # Update the machine PATH only when it would shadow the selected interpreter.
        $data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($directory))
        $definition = ${function:Get-PathWithPythonFirst}.ToString()
        $code = "`$ErrorActionPreference='Stop'`r`nfunction Get-PathWithPythonFirst {`r`n$definition`r`n}`r`n" + @'
$directory=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DATA__'))
$current=[Environment]::GetEnvironmentVariable('Path','Machine')
[Environment]::SetEnvironmentVariable('Path',(Get-PathWithPythonFirst $current $directory),'Machine')
'@
        Invoke-ElevatedCode ($code.Replace('__DATA__',$data))
        $machine = Get-PersistentVariable 'Path' 'Machine'
    }
    $newUser = Get-PathWithPythonFirst $user $directory
    Set-PersistentVariable 'Path' $newUser 'User'
    Set-PersistentVariable 'BRC_DETR_PYTHON' $Python 'User'
    $env:Path = [Environment]::ExpandEnvironmentVariables($machine + ';' + $newUser)
    $env:BRC_DETR_PYTHON = $Python
    $resolved = Find-PythonOnPath $env:Path
    if ($resolved -ine $Python) { throw "系统 python 路径校验失败：$resolved；预期 $Python。" }
    Invoke-Checked $resolved @('-c',"import sys,struct; assert sys.version_info[:2]==(3,10) and struct.calcsize('P')==8 and sys.prefix==sys.base_prefix; print('系统 python 已验证：'+sys.executable)") 30
}

function Assert-V69Directory([string]$Directory) {
    if (!$Directory) { return }
    foreach ($name in @('MotorInspection.exe','AnomalyModel\index_runtime.cp310-win_amd64.pyd','AnomalyModel\models\model.joblib','ImpactModel\inspection_runtime.cp310-win_amd64.pyd','ImpactModel\models\model.pth','TrainingRuntime\training_runtime.cp310-win_amd64.pyd')) {
        if (!(Test-Path -LiteralPath (Join-Path $Directory $name) -PathType Leaf)) { throw "V69 发布目录缺少 $name。" }
    }
    if ((Get-Item -LiteralPath (Join-Path $Directory 'MotorInspection.exe')).VersionInfo.FileMajorPart -ne 69) { throw '请选择 V69 发布目录。' }
}

function Install-V69System {
    if (![Environment]::Is64BitOperatingSystem -or ![Environment]::Is64BitProcess -or [Environment]::OSVersion.Version.Major -lt 10) { throw '需要 Windows 10/11 x64 和 64 位 PowerShell。' }
    if (@(Get-Process -Name MotorInspection -ErrorAction SilentlyContinue).Count -gt 0) { throw '请先关闭电机检测软件，再安装或检查。' }
    Assert-V69Directory $AppDirectory
    $mode = Get-Acceleration $Accelerator (Get-NvidiaStatus)
    if ($CheckOnly) {
        $python = Find-SystemPython310 $PythonExe
        if (!$python) { throw '未找到已安装的 Python 3.10 x64。' }
        Verify-SystemRuntime $python $mode $AppDirectory
        return
    }
    $cache = Join-Path $WorkRoot 'downloads'
    $logs = Join-Path $WorkRoot 'logs'
    New-Item -ItemType Directory -Path $cache,$logs -Force | Out-Null
    $script:InstallLogs = $logs
    $transcript = Join-Path $logs ('install_system_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.log')
    Start-Transcript -LiteralPath $transcript -Force | Out-Null
    try {
        Write-Host "安装日志：$transcript"
        Write-Host "推理组件：$mode。直接安装到已有/新装的 Python，不创建虚拟环境。"
        $python = Ensure-SystemPython $PythonExe $cache $logs
        $script:PythonNeedsElevation = !(Test-SitePackagesWritable $python)
        $vc = Join-Path $env:SystemRoot 'System32\msvcp140.dll'
        if (!(Test-Path -LiteralPath $vc) -or [version](Get-Item -LiteralPath $vc).VersionInfo.FileVersion -lt [version]'14.44.0.0' -or !(Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\vcruntime140_1.dll'))) {
            $installer = Join-Path $cache 'vc_redist.x64.exe'
            Get-SignedDownload 'https://aka.ms/vc14/vc_redist.x64.exe' $installer 'O=Microsoft Corporation'
            $p = Start-Process -FilePath $installer -ArgumentList '/install /quiet /norestart' -Verb RunAs -WindowStyle Hidden -Wait -PassThru
            if ($p.ExitCode -notin @(0,3010)) { throw "VC++ 运行库安装失败：$($p.ExitCode)" }
        }
        Install-SystemDependencies $python $mode
        try { Verify-SystemRuntime $python $mode $AppDirectory }
        catch {
            if ($mode -ne 'cu128' -or $Accelerator -ne 'Auto') { throw }
            Write-Host ('GPU 实际校验失败，改装 CPU 组件：' + $_.Exception.Message)
            Install-SystemDependencies $python 'cpu'
            Verify-SystemRuntime $python 'cpu' $AppDirectory
            $mode = 'cpu'
        }
        Set-PersistentPython $python $logs
        Write-Host "安装完成：$python；推理组件 $mode。" -ForegroundColor Green
        Write-Host '请重启电脑，使桌面/资源管理器获得新的系统配置；之后直接双击 MotorInspection.exe。'
        if (!$AppDirectory) { Write-Host '已验证 Python、依赖和实际计算算子；本次没有指定模型目录，未执行现场模型加载检查。' }
    } catch {
        Write-Host ('安装失败详情：' + $_.Exception.ToString())
        Write-Host $_.ScriptStackTrace
        throw
    } finally { Stop-Transcript | Out-Null }
}

if (!$LibraryOnly) {
    try { Install-V69System; exit 0 }
    catch { Write-Host ('安装/检查未完成：' + $_.Exception.Message) -ForegroundColor Red; Write-Host ('日志目录：' + (Join-Path $WorkRoot 'logs')); exit 1 }
}

