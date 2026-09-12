param([Parameter(Mandatory=$true)][string]$Release, [Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Output -Force | Out-Null
if (Test-Path -LiteralPath (Join-Path $Release 'ImpactModel')) { throw 'Comparison must not ship DETR runtime or weights.' }
$process = Start-Process -FilePath (Join-Path $Release 'MotorInspection.exe') -ArgumentList '--offline' -WorkingDirectory $Release -WindowStyle Hidden -PassThru
try {
    $ready=$false
    for ($attempt=0; $attempt -lt 90; $attempt++) {
        Start-Sleep -Seconds 1
        $process.Refresh()
        if ($process.HasExited) { throw 'Comparison app exited.' }
        $logs = @(Get-ChildItem -LiteralPath (Join-Path $Release 'logs\diagnostics') -Filter '*.log' -ErrorAction SilentlyContinue)
        if (!$logs.Count) { continue }
        $raw = ($logs | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw }) -join "`n"
        if ($raw -match '异常指数模型预热完毕' -and $raw -match '对照版已停用突变异音模型') { $ready=$true; break }
    }
    if (!$ready) { throw 'Anomaly model did not warm or disabled marker is missing.' }
    $process.Refresh()
    if (!$process.Responding -or $process.MainWindowHandle -eq 0 -or $process.MainWindowTitle -notmatch '突变异音已停用.*对照版') { throw 'Comparison window title/state invalid.' }
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($process.Id)")
    if ($children | Where-Object { $_.CommandLine -match "inspection_runtime|run\('detect'\)" }) { throw 'DETR child process unexpectedly started.' }
    if ($raw -match 'role=impact-model|impact.inference|突变异音检测模型预热完毕|test.begin|sdk.start|sdk.read') { throw 'Unexpected DETR/hardware activity.' }
    if ($raw -notmatch 'role=anomaly-model') { throw 'Anomaly process telemetry missing.' }
    Copy-Item -LiteralPath (Join-Path $Release 'logs') -Destination (Join-Path $Output 'logs') -Recurse
    $result = 'PASS: actual comparison exe responsive, disabled title visible, anomaly model warmed, no DETR package/process/telemetry, no hardware startup.'
    Set-Content -LiteralPath (Join-Path $Output 'checks.txt') -Value $result -Encoding utf8
    Write-Output $result
} finally {
    if (!$process.HasExited) { [void]$process.CloseMainWindow(); if (!$process.WaitForExit(8000)) { Stop-Process -Id $process.Id -Force } }
}
