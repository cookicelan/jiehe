param([Parameter(Mandatory=$true)][string]$Archive,[Parameter(Mandatory=$true)][string]$TestRoot)
$ErrorActionPreference='Stop'
$testDirectory=[IO.Path]::GetFullPath($TestRoot)
if (Test-Path -LiteralPath $testDirectory) { throw 'Use a fresh test directory.' }
$source=Split-Path $PSScriptRoot -Parent
$setup=Join-Path $testDirectory 'setup'
$packages=Join-Path $setup 'packages'
$runtime=Join-Path $testDirectory 'runtime'
$cache=Join-Path $runtime 'downloads'
New-Item -ItemType Directory -Path $packages,$cache -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'Install-V69.ps1') -Destination $setup
Copy-Item -LiteralPath $Archive -Destination (Join-Path $packages 'python.3.10.11.nupkg')
. (Join-Path $setup 'Install-V69.ps1') -LibraryOnly
function Require([bool]$Value) { if (!$Value) { throw 'Assertion failed' } }
function Invoke-WebRequest { throw 'Bundled bootstrap must work without network.' }
$partial=Join-Path $runtime 'python-3.10.11-nuget'
New-Item -ItemType Directory -Path $partial | Out-Null
[IO.File]::WriteAllText((Join-Path $partial 'previous.txt'),'incomplete install')
[IO.File]::WriteAllText((Join-Path $cache 'python.3.10.11.nupkg'),'corrupt cache')
$base=Get-PortablePython $runtime $cache
Require (Test-Python310 $base)
Write-Host 'PASS bundled bootstrap repairs corrupt cache without network or MSI'
$backup=@(Get-ChildItem -LiteralPath $runtime -Directory -Filter 'python-incomplete-*')
Require ($backup.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $backup[0].FullName 'previous.txt')))
Write-Host 'PASS interrupted extraction preserved and recovered'
Require ((Get-PortablePython $runtime $cache) -eq $base)
Require (@(Get-ChildItem -LiteralPath $runtime -Directory -Filter 'python-stage-*').Count -eq 0)
Write-Host 'PASS repeated bootstrap reuses completed runtime'
$venv=Join-Path $runtime 'test-venv'
Invoke-Checked $base @('-m','venv',$venv) 180
$python=Join-Path $venv 'Scripts\python.exe'
Invoke-Checked $python @('-c',"import sys,pip,struct; assert sys.version_info[:3]==(3,10,11); assert struct.calcsize('P')==8; assert sys.prefix!=sys.base_prefix; assert 'python-3.10.11-nuget' in sys.base_prefix; print(sys.base_prefix)")
Write-Host 'PASS isolated venv and pip run from private Python base'
Write-Host 'TOTAL=4 PASS=4 FAIL=0 SKIP=0 ERROR=0'
