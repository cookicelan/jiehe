param([Parameter(Mandatory=$true)][string]$Python, [Parameter(Mandatory=$true)][string]$V69Directory)
$ErrorActionPreference = 'Stop'
$setup = Split-Path $PSScriptRoot -Parent
. (Join-Path $setup 'Install-V69.ps1') -LibraryOnly
$script:passed = 0
function Check([string]$Name,[scriptblock]$Body) { & $Body; $script:passed++; Write-Host "PASS $Name" }
function Require([bool]$Value) { if (!$Value) { throw 'Assertion failed' } }
function Reject([scriptblock]$Body) { $rejected=$false; try { & $Body } catch { $rejected=$true }; Require $rejected }

Check '无显卡自动选CPU' { Require ((Get-Acceleration Auto '') -eq 'cpu') }
Check '旧驱动自动选CPU' { Require ((Get-Acceleration Auto 'CUDA Version: 12.7') -eq 'cpu') }
Check 'CUDA12.8驱动自动选GPU' { Require ((Get-Acceleration Auto 'CUDA Version: 12.8') -eq 'cu128') }
Check '更新驱动可运行CUDA12.8' { Require ((Get-Acceleration Auto 'CUDA Version: 13.2') -eq 'cu128') }
Check '强制CPU不受显卡影响' { Require ((Get-Acceleration CPU 'CUDA Version: 13.2') -eq 'cpu') }
Check '强制GPU但驱动不足报错' { Reject { Get-Acceleration CUDA128 'CUDA Version: 12.7' } }
Check '驱动输出不可解析时选CPU' { Require ((Get-Acceleration Auto 'NVIDIA-SMI has failed') -eq 'cpu') }
Check '正确Python3.10x64可用' { Require (Test-Python310 $Python) }
Check '缺失Python不可用' { Require (!(Test-Python310 'Z:\does-not-exist\python.exe')) }
Check 'Windows商店占位命令被排除' { Require (!(Test-Python310 (Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\python.exe'))) }
Check '显式错误Python报错' { Reject { Find-Python310 'Z:\missing\python.exe' } }
Check '显式正确Python可定位' { Require ((Find-Python310 $Python) -eq $Python) }
Check '缺失发布组件报错' { Reject { Assert-Package (Join-Path $setup 'tests') } }
Check 'V69发布组件完整' { Assert-Package $V69Directory }
Check '进程标准输出和错误输出分别捕获' {
    $r=Invoke-Native $Python @('-c',"import sys; print('normal'); print('error',file=sys.stderr); sys.exit(7)")
    Require ($r.Code -eq 7 -and $r.Output.Contains('normal') -and $r.Error.Contains('error'))
}
Check '非零退出码不冒充成功' { Reject { Invoke-Checked $Python @('-c','raise SystemExit(9)') } }
Check '进程超时终止并报错' { Reject { Invoke-Native $Python @('-c','import time; time.sleep(60)') 1 } }
Check '中文空格引号百分号和尾随斜杠参数保真' {
    $values=@('中文 空格','a"b','C:\dir with space\','100% & value','')
    $r=Invoke-Native $Python (@('-c','import sys,json; print(json.dumps(sys.argv[1:],ensure_ascii=False))')+$values)
    $actual=$r.Output | ConvertFrom-Json
    Require ($r.Code -eq 0 -and $actual.Count -eq $values.Count)
    for($i=0;$i -lt $values.Count;$i++){Require ($actual[$i] -ceq $values[$i])}
}
Check '模型Python不继承外部PYTHONHOME和PYTHONPATH' {
    $beforeHome=$env:PYTHONHOME; $beforePath=$env:PYTHONPATH
    try {
        $env:PYTHONHOME='Z:\invalid';$env:PYTHONPATH='Z:\invalid'
        $r=Invoke-Native $Python @('-c',"import os; assert 'PYTHONHOME' not in os.environ and 'PYTHONPATH' not in os.environ")
        Require ($r.Code -eq 0)
    } finally {$env:PYTHONHOME=$beforeHome;$env:PYTHONPATH=$beforePath}
}
Check '未安装时启动明确报错' { Reject { Start-V69 $V69Directory (Join-Path $setup 'missing-location.json') $true } }
Check '安装脚本WindowsPowerShell5语法检查' {
    $tokens=$null;$errors=$null
    [Management.Automation.Language.Parser]::ParseFile((Join-Path $setup 'Install-V69.ps1'),[ref]$tokens,[ref]$errors) | Out-Null
    Require ($errors.Count -eq 0)
}
Check '安装成功不重复执行' {
    $script:Attempts = 0
    function Install-V69Environment { $script:Attempts++ }
    Invoke-SetupWithFallback
    Require ($script:Attempts -eq 1)
}
Check 'GPU校验失败自动转CPU且只重试一次' {
    $script:Attempts = 0
    function Install-V69Environment {
        $script:Attempts++
        if ($script:Attempts -eq 1) { $script:GpuValidationFailed=$true; throw 'GPU mock failure' }
        Require ($Accelerator -eq 'CPU')
    }
    Invoke-SetupWithFallback
    Require ($script:Attempts -eq 2)
}
Check '普通安装错误不被GPU降级掩盖' {
    $script:Attempts = 0
    function Install-V69Environment { $script:Attempts++; throw 'network mock failure' }
    Reject { Invoke-SetupWithFallback }
    Require ($script:Attempts -eq 1)
}
Check 'CPU降级仍失败明确报错且不无限重试' {
    $script:Attempts = 0
    function Install-V69Environment { $script:Attempts++; $script:GpuValidationFailed=$true; throw 'mock failure' }
    Reject { Invoke-SetupWithFallback }
    Require ($script:Attempts -eq 2)
}
Check '超时清理派生Python子进程' {
    $pidFile = [IO.Path]::GetTempFileName()
    try {
        $code = "import subprocess,sys,time,pathlib; p=subprocess.Popen([sys.executable,'-c','import time;time.sleep(60)']); pathlib.Path(sys.argv[1]).write_text(str(p.pid)); time.sleep(60)"
        Reject { Invoke-Native $Python @('-c',$code,$pidFile) 2 }
        $childId = [int](Get-Content -LiteralPath $pidFile -Raw)
        Require (!(Get-Process -Id $childId -ErrorAction SilentlyContinue))
    } finally { Remove-Item -LiteralPath $pidFile -ErrorAction SilentlyContinue }
}
Check '缺失缓存不视为哈希正确' { Require (!(Test-PackageHash 'Z:\missing.nupkg' ([Convert]::ToBase64String((New-Object byte[] 64))))) }
Check '损坏缓存被拒绝' {
    $file=[IO.Path]::GetTempFileName()
    try { [IO.File]::WriteAllText($file,'corrupt'); Require (!(Test-PackageHash $file ([Convert]::ToBase64String((New-Object byte[] 64))))) }
    finally { Remove-Item -LiteralPath $file }
}
Check '正确SHA512缓存通过' {
    $file=[IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file,'abc',(New-Object Text.UTF8Encoding($false)))
        # Standard SHA512 test vector for abc.
        $digest='3a81oZNherrMQXNJriBBMRLm+k6JqX6iCp7u5ktV05ohkpkqJ0/BqDa6PCOj/uu9RU1EI2Q86A4qmslPpUyknw=='
        Require (Test-PackageHash $file $digest)
    } finally { Remove-Item -LiteralPath $file }
}
function Make-Zip([string]$File,[string]$Name) {
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    $z=[IO.Compression.ZipFile]::Open($File,[IO.Compression.ZipArchiveMode]::Create)
    try { $entry=$z.CreateEntry($Name); $writer=New-Object IO.StreamWriter($entry.Open()); $writer.Write('fixture'); $writer.Dispose() }
    finally { $z.Dispose() }
}
foreach ($bad in @('../outside.txt','/rooted.txt','C:/drive.txt','tools/file:stream')) {
    Check ("解压拒绝路径 $bad") {
        $fixture=Join-Path ([IO.Path]::GetTempPath()) ('v69-zip-'+[Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $fixture | Out-Null
        $zip=Join-Path $fixture 'fixture.zip';$out=Join-Path $fixture 'out'
        Make-Zip $zip $bad
        Reject { Expand-CheckedZip $zip $out }
        Require (!(Test-Path -LiteralPath $out))
        Remove-Item -LiteralPath $zip
        Remove-Item -LiteralPath $fixture
    }
}
Check '正常ZIP文件按原内容解压' {
    $fixture=Join-Path ([IO.Path]::GetTempPath()) ('v69-zip-'+[Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $fixture | Out-Null
    $zip=Join-Path $fixture 'fixture.zip';$out=Join-Path $fixture 'out'
    Make-Zip $zip 'tools/file.txt'
    Expand-CheckedZip $zip $out
    Require ((Get-Content -LiteralPath (Join-Path $out 'tools/file.txt') -Raw) -eq 'fixture')
    Remove-Item -LiteralPath (Join-Path $out 'tools/file.txt')
    Remove-Item -LiteralPath (Join-Path $out 'tools'),$out,$zip,$fixture
}
Write-Host "TOTAL=$script:passed PASS=$script:passed FAIL=0 SKIP=0 ERROR=0"
