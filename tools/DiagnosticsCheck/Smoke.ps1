param([Parameter(Mandatory=$true)][string]$Release, [Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$process = Start-Process -FilePath (Join-Path $Release 'MotorInspection.exe') -ArgumentList '--offline' -WorkingDirectory $Release -WindowStyle Hidden -PassThru
try {
    $ready = $false
    for ($attempt=0; $attempt -lt 90; $attempt++) {
        Start-Sleep -Seconds 1
        $process.Refresh()
        if ($process.HasExited) { throw 'Diagnostic application exited during startup.' }
        $logs = @(Get-ChildItem -LiteralPath (Join-Path $Release 'logs\diagnostics') -Filter '*.log' -ErrorAction SilentlyContinue)
        if ($logs.Count) {
            $raw = ($logs | ForEach-Object {Get-Content -LiteralPath $_.FullName -Raw}) -join "`n"
            if ($raw -match '突变异音检测模型预热完毕' -and $raw -match '异常指数模型预热完毕') { $ready=$true; break }
        }
    }
    if (!$ready) { throw 'Both models did not warm up before the offline check deadline.' }
    $process.Refresh()
    if ($process.MainWindowHandle -eq 0 -or !$process.Responding) { throw 'Diagnostic window is unresponsive.' }
    if ($process.MainWindowTitle -notmatch 'V56 采集诊断版|采集诊断已启用') { throw ('Wrong window title: ' + $process.MainWindowTitle) }
    if ($raw -match '启动自动初始化|test.begin|sdk.start|sdk.read') { throw 'Offline check unexpectedly attempted acquisition/hardware startup.' }
    if ($raw -notmatch 'resources.memory' -or $raw -notmatch 'role=impact-model' -or $raw -notmatch 'role=anomaly-model') {
        throw 'Expected process/system telemetry is missing.'
    }
    Copy-Item -LiteralPath (Join-Path $Release 'logs') -Destination (Join-Path $Output 'logs') -Recurse
    $result = 'PASS: actual published exe responds, diagnostics title is visible, both models warmed up, resource telemetry persisted, no hardware startup.'
    Set-Content -LiteralPath (Join-Path $Output 'checks.txt') -Encoding utf8 -Value $result
    Write-Output $result
}
finally {
    if (!$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(8000)) { Stop-Process -Id $process.Id -Force }
    }
}
