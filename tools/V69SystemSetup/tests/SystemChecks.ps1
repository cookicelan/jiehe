param([Parameter(Mandatory=$true)][string]$Python,[Parameter(Mandatory=$true)][string]$V69Directory,[Parameter(Mandatory=$true)][string]$TestRoot)
$ErrorActionPreference='Stop'
$setup=Split-Path $PSScriptRoot -Parent
. (Join-Path $setup 'Install-V69System.ps1') -LibraryOnly
$fixture=[IO.Path]::GetFullPath($TestRoot)
if (Test-Path -LiteralPath $fixture) { throw 'Use a fresh test directory.' }
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$cache=Join-Path $fixture 'cache';$logs=Join-Path $fixture 'logs'
New-Item -ItemType Directory -Path $cache,$logs -Force | Out-Null
$script:passed=0
function Require([bool]$Condition) { if (!$Condition) { throw 'Assertion failed' } }
function Reject([scriptblock]$Body,[string]$Contains='') {
    try { & $Body } catch { if ($Contains) { Require ($_.Exception.Message.Contains($Contains)) }; return }
    throw 'Expected rejection'
}
function Check([string]$Name,[scriptblock]$Body) { & $Body; $script:passed++; Write-Host "PASS $Name" }
Check 'real installed Python 3.10 x64 accepted' { Require (Test-Python310 $Python) }
Check 'missing Python rejected' { Require (!(Test-Python310 'Z:\missing\python.exe')) }
Check 'Microsoft Store alias rejected' { Require (!(Test-Python310 (Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\python.exe'))) }
Check 'virtual Python rejected' {
    $venv=Join-Path $fixture 'venv-fixture'
    Invoke-Checked $Python @('-m','venv','--without-pip',$venv) 120
    Require (!(Test-Python310 (Join-Path $venv 'Scripts\python.exe')))
}
Check 'explicit installed Python is used' { Require ((Find-SystemPython310 $Python) -eq $Python) }
Check 'invalid explicit Python does not trigger installation' { Reject { Ensure-SystemPython 'Z:\missing\python.exe' $cache $logs } 'Python 3.10' }
Check 'already installed Python skips downloads and installer' {
    function Find-SystemPython310 { return $Python }
    function Get-SignedDownload { throw 'Unexpected download' }
    function Invoke-Native { throw 'Unexpected installer' }
    Require ((Ensure-SystemPython '' $cache $logs) -eq $Python)
}
Check 'missing Python uses official installer and detailed log' {
    $script:findCount=0;$script:downloadCount=0
    function Find-SystemPython310 { $script:findCount++; if ($script:findCount -gt 1) { return $Python }; return $null }
    function Get-SignedDownload($Url) { Require ($Url -eq 'https://www.python.org/ftp/python/3.10.11/python-3.10.11-amd64.exe');$script:downloadCount++ }
    function Invoke-Native($File,$Arguments) {
        Require ($File.EndsWith('python-3.10.11-amd64.exe'))
        Require ($Arguments -contains '/log' -and $Arguments -contains 'Include_pip=1' -and $Arguments -contains 'InstallAllUsers=0')
        Require (!(($Arguments -join ' ') -match 'venv|nuget'))
        return @{Code=0;Error=''}
    }
    Require ((Ensure-SystemPython '' $cache $logs) -eq $Python)
    Require ($script:downloadCount -eq 1)
}
Check '1603 retains detailed log reference and aborts' {
    function Find-SystemPython310 { return $null }
    function Get-SignedDownload {}
    function Invoke-Native { return @{Code=1603;Error=''} }
    Reject { Ensure-SystemPython '' $cache $logs } '1603'
    Reject { Ensure-SystemPython '' $cache $logs } 'python_setup_'
}
Check '3010 is accepted only if Python then runs' {
    $script:findCount=0
    function Find-SystemPython310 { $script:findCount++;if($script:findCount -gt 1){return $Python};return $null }
    function Get-SignedDownload {}
    function Invoke-Native { return @{Code=3010;Error=''} }
    Require ((Ensure-SystemPython '' $cache $logs) -eq $Python)
}
Check 'successful installer with missing interpreter is rejected' {
    function Find-SystemPython310 { return $null }
    function Get-SignedDownload {}
    function Invoke-Native { return @{Code=0;Error=''} }
    Reject { Ensure-SystemPython '' $cache $logs } '仍未找到'
}
Check 'wrong Python version or architecture rejected' {
    function Invoke-Native { return @{Code=1} }
    Require (!(Test-Python310 $Python))
}
Check 'PATH preserves unrelated entries and removes selected duplicates' {
    $new=Get-PathWithPythonFirst 'C:\Windows;%CUSTOM%;"c:\python310\";C:\Python310\Scripts;D:\Tools' 'C:\Python310'
    Require ($new -eq 'C:\Python310;C:\Python310\Scripts;C:\Windows;%CUSTOM%;D:\Tools')
}
Check 'empty PATH can be configured' { Require ((Get-PathWithPythonFirst '' 'C:\Python310') -eq 'C:\Python310;C:\Python310\Scripts') }
Check 'ambiguous semicolon directory rejected' { Reject { Get-PathWithPythonFirst '' 'C:\Python;310' } }
$preferred=Join-Path $fixture 'preferred';$other=Join-Path $fixture 'other'
New-Item -ItemType Directory -Path $preferred,$other | Out-Null
[IO.File]::WriteAllText((Join-Path $preferred 'python.exe'),'fixture')
[IO.File]::WriteAllText((Join-Path $other 'python.exe'),'fixture')
Check 'PATH resolution observes first matching python.exe' { Require ((Find-PythonOnPath "$other;$preferred") -eq (Join-Path $other 'python.exe')) }
Check 'PATH resolution handles quoted directories' { Require ((Find-PythonOnPath ('"'+$preferred+'"')) -eq (Join-Path $preferred 'python.exe')) }
Check 'missing PATH interpreter is not reported as working' { Require (!(Find-PythonOnPath 'Z:\missing')) }
Check 'current-user configuration replaces old private DETR path' {
    $beforePath=$env:Path;$beforeDetr=$env:BRC_DETR_PYTHON
    try {
        $script:fakeEnvironment=@{ 'Machine:Path'='C:\Windows'; 'User:Path'='D:\Tools'; 'User:BRC_DETR_PYTHON'='C:\old\venv\Scripts\python.exe' }
        function Get-PersistentVariable($Name,$Scope) { return $script:fakeEnvironment[($Scope+':'+$Name)] }
        function Set-PersistentVariable($Name,$Value,$Scope) { $script:fakeEnvironment[($Scope+':'+$Name)]=$Value }
        function Invoke-ElevatedCode { throw 'Unneeded elevation' }
        function Invoke-Checked {}
        Set-PersistentPython (Join-Path $preferred 'python.exe') $logs
        Require ($script:fakeEnvironment['User:BRC_DETR_PYTHON'] -eq (Join-Path $preferred 'python.exe'))
        Require ($script:fakeEnvironment['User:Path'].StartsWith($preferred+';'))
        Require ($script:fakeEnvironment['Machine:Path'] -eq 'C:\Windows')
        Require (@(Get-ChildItem -LiteralPath $logs -Filter 'path_backup_*.json').Count -gt 0)
    } finally { $env:Path=$beforePath;$env:BRC_DETR_PYTHON=$beforeDetr }
}
Check 'conflicting machine PATH requests elevation and uses selected Python' {
    $beforePath=$env:Path;$beforeDetr=$env:BRC_DETR_PYTHON
    try {
        $script:fakeEnvironment=@{ 'Machine:Path'=$other; 'User:Path'='D:\Tools'; 'User:BRC_DETR_PYTHON'='' }
        $script:elevations=0
        function Get-PersistentVariable($Name,$Scope) { return $script:fakeEnvironment[($Scope+':'+$Name)] }
        function Set-PersistentVariable($Name,$Value,$Scope) { $script:fakeEnvironment[($Scope+':'+$Name)]=$Value }
        function Invoke-ElevatedCode($Code) {
            $tokens=$null;$errors=$null
            [Management.Automation.Language.Parser]::ParseInput($Code,[ref]$tokens,[ref]$errors) | Out-Null
            Require ($errors.Count -eq 0)
            $script:fakeEnvironment['Machine:Path']=Get-PathWithPythonFirst $other $preferred
            $script:elevations++
        }
        function Invoke-Checked {}
        Set-PersistentPython (Join-Path $preferred 'python.exe') $logs
        Require ($script:elevations -eq 1)
        Require ((Find-PythonOnPath $env:Path) -eq (Join-Path $preferred 'python.exe'))
    } finally { $env:Path=$beforePath;$env:BRC_DETR_PYTHON=$beforeDetr }
}
Check 'cancelled administrator action does not report configured' {
    $script:fakeEnvironment=@{ 'Machine:Path'=$other; 'User:Path'='D:\Tools'; 'User:BRC_DETR_PYTHON'='' }
    function Get-PersistentVariable($Name,$Scope) { return $script:fakeEnvironment[($Scope+':'+$Name)] }
    function Set-PersistentVariable { throw 'Must not write user state after cancellation' }
    function Invoke-ElevatedCode { throw 'cancelled' }
    Reject { Set-PersistentPython (Join-Path $preferred 'python.exe') $logs } 'cancelled'
}
foreach ($mode in @('cpu','cu128')) {
    Check ("dependencies install into selected base Python ($mode)") {
        $script:commands=New-Object Collections.Generic.List[object]
        function Invoke-SystemPython($File,$Arguments) { Require ($File -eq $Python);$script:commands.Add($Arguments) }
        function Invoke-Checked($File,$Arguments) { Require ($File -eq $Python);Require (($Arguments -join ' ') -eq '-m pip check') }
        Install-SystemDependencies $Python $mode
        $pip=@($script:commands | Where-Object { $_[1] -eq 'pip' })
        Require ($pip.Count -eq 3)
        foreach($command in $pip){Require ($command -contains '--no-user');Require (!(($command -join ' ') -match 'venv'))}
        Require (($pip[-1] -join ' ').Contains('torch==2.11.0+'+$mode))
    }
}
Check 'elevated Python worker preserves args and captures harmless stderr' {
    $script:PythonNeedsElevation=$true;$script:InstallLogs=$logs
    function Start-Process($FilePath,$ArgumentList,$Verb,$WindowStyle,[switch]$Wait,[switch]$PassThru) {
        Require ($Verb -eq 'RunAs' -and $WindowStyle -eq 'Hidden')
        # Run the exact worker code without requesting UAC during isolated tests.
        return Microsoft.PowerShell.Management\Start-Process -FilePath $FilePath -ArgumentList $ArgumentList -WindowStyle Hidden -Wait -PassThru
    }
    Invoke-SystemPython $Python @('-c',"import sys; assert sys.argv[1]=='中文 空格'; print('ok'); print('warning',file=sys.stderr)",'中文 空格') 60
    $script:PythonNeedsElevation=$false
}
Check 'real V69 resources accepted' { Assert-V69Directory $V69Directory }
Check 'software directory optional' { Assert-V69Directory '' }
Check 'invalid software directory rejected before installation' { Reject { Assert-V69Directory $fixture } '缺少' }
Check 'no-model runtime check does not assume software beside installer' {
    function Invoke-Checked($File,$Arguments) { Require ($File -eq $Python);Require ($Arguments -notcontains '--app') }
    Verify-SystemRuntime $Python cpu ''
}
Check 'explicit model directory passed without mutation' {
    function Invoke-Checked($File,$Arguments) { Require ($File -eq $Python);Require ($Arguments -contains $V69Directory -and $Arguments -contains '--app') }
    Verify-SystemRuntime $Python cpu $V69Directory
}
Check 'automatic GPU choice follows compatible driver' { Require ((Get-Acceleration Auto 'CUDA Version: 12.8') -eq 'cu128') }
Check 'customer CUDA12.4 driver selects CPU' { Require ((Get-Acceleration Auto 'Driver Version: 552.22 CUDA Version: 12.4') -eq 'cpu') }
Check 'missing or failed NVIDIA query selects CPU' { Require ((Get-Acceleration Auto '') -eq 'cpu') }
Check 'forced CPU works with NVIDIA driver' { Require ((Get-Acceleration CPU 'CUDA Version: 13.2') -eq 'cpu') }
Check 'forced unsupported GPU rejected' { Reject { Get-Acceleration CUDA128 'CUDA Version: 12.4' } }
Check 'Windows PowerShell 5 syntax valid' {
    $tokens=$null;$errors=$null
    [Management.Automation.Language.Parser]::ParseFile((Join-Path $setup 'Install-V69System.ps1'),[ref]$tokens,[ref]$errors) | Out-Null
    Require ($errors.Count -eq 0)
}
Check 'stdout stderr and exit status not swallowed' {
    $r=Invoke-Native $Python @('-c',"import sys; print('out'); print('err',file=sys.stderr); sys.exit(7)") 30
    Require ($r.Code -eq 7 -and $r.Output.Contains('out') -and $r.Error.Contains('err'))
}
Check 'timeout terminates owned process' { Reject { Invoke-Native $Python @('-c','import time;time.sleep(60)') 1 } '超时' }
Check 'running V69 blocks dependency changes' {
    function Get-Process { return @{Id=123} }
    Reject { Install-V69System } '关闭'
}
Check 'check-only never downloads installs or updates PATH' {
    $CheckOnly=$true;$AppDirectory='';$PythonExe=$Python
    function Get-Process {}
    function Get-NvidiaStatus { return '' }
    function Find-SystemPython310 { return $Python }
    function Verify-SystemRuntime($File,$Mode,$Directory) { Require ($File -eq $Python -and $Mode -eq 'cpu' -and !$Directory) }
    function Ensure-SystemPython { throw 'Unexpected installation' }
    function Set-PersistentPython { throw 'Unexpected PATH mutation' }
    Install-V69System
}
foreach($scenario in @('success','gpu-fallback','cpu-failure','dependency-failure')) {
    Check ("installation transaction $scenario") {
        $CheckOnly=$false;$WorkRoot=Join-Path $fixture $scenario;$AppDirectory='';$PythonExe=$Python
        $Accelerator='Auto';$script:installCount=0;$script:verifyCount=0;$script:pathCount=0
        function Get-Process {}
        function Get-NvidiaStatus { if($scenario -eq 'gpu-fallback'){return 'CUDA Version: 12.8'};return '' }
        function Ensure-SystemPython { return $Python }
        function Test-SitePackagesWritable { return $true }
        function Install-SystemDependencies($File,$Mode) { $script:installCount++;if($scenario -eq 'dependency-failure'){throw 'download failed'} }
        function Verify-SystemRuntime($File,$Mode) {
            $script:verifyCount++
            if($scenario -eq 'cpu-failure'){throw 'model failed'}
            if($scenario -eq 'gpu-fallback' -and $script:verifyCount -eq 1){throw 'GPU operator failed'}
            if($scenario -eq 'gpu-fallback'){Require ($Mode -eq 'cpu')}
        }
        function Set-PersistentPython { $script:pathCount++ }
        if($scenario -match 'failure') { Reject { Install-V69System };Require ($script:pathCount -eq 0 -and $script:installCount -eq 1) }
        else { Install-V69System;Require ($script:pathCount -eq 1);Require ($script:installCount -eq $(if($scenario -eq 'gpu-fallback'){2}else{1})) }
    }
}
Write-Host "TOTAL=$script:passed PASS=$script:passed FAIL=0 SKIP=0 ERROR=0"
