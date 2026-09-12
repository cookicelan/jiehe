param([Parameter(Mandatory=$true)][string]$Release, [Parameter(Mandatory=$true)][string]$Output, [string]$Executable='MotorInspection.exe')
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Output -Force | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class BrCWindowCapture {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr handle, IntPtr target, uint flags);
}
'@
$process = Start-Process -FilePath (Join-Path $Release $Executable) -ArgumentList '--offline' -WorkingDirectory $Output -WindowStyle Hidden -PassThru
try {
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        Start-Sleep -Seconds 1
        $process.Refresh()
        if ($process.HasExited) { throw 'Application exited before startup validation.' }
        $log = Join-Path $Release ('logs\' + (Get-Date -Format 'yyyyMMdd') + '.log')
        if ((Test-Path -LiteralPath $log) -and ((Get-Content -Raw -LiteralPath $log) -match '突变异音检测模型预热完毕')) { break }
    }
    $process.Refresh()
    if ($process.MainWindowHandle -eq 0 -or !$process.Responding) { throw 'Application window is not responding.' }
    $logText = Get-Content -Raw -LiteralPath $log
    if ($logText -notmatch '突变异音检测模型预热完毕' -or $logText -notmatch '异常指数模型预热完毕' -or $logText -match '预热失败') { throw ('Warmup failed: ' + $logText) }
    if ($logText -match 'DETR|SVM|R101|cuda|固定矩阵') { throw ('Technical details in operator log: ' + $logText) }
    if ($logText -match '自动连接运动控制卡|允许真实输出') { throw 'Offline mode attempted hardware startup.' }
    Copy-Item -LiteralPath $log -Destination (Join-Path $Output 'startup.log')
    $rect = New-Object BrCWindowCapture+Rect
    [void][BrCWindowCapture]::GetWindowRect($process.MainWindowHandle, [ref]$rect)
    $bitmap = New-Object System.Drawing.Bitmap(($rect.Right-$rect.Left), ($rect.Bottom-$rect.Top))
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $hdc = $graphics.GetHdc()
    try { [void][BrCWindowCapture]::PrintWindow($process.MainWindowHandle, $hdc, 2) }
    finally { $graphics.ReleaseHdc($hdc) }
    $bitmap.Save((Join-Path $Output 'startup.png'))
    $graphics.Dispose()
    $bitmap.Dispose()
    Write-Output ('PASS: exe window responds; specified DETR R101 warmed up; no hardware startup. PID=' + $process.Id)
}
finally {
    if (!$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(5000)) { Stop-Process -Id $process.Id -Force }
    }
}
