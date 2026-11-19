param([string]$Exe = (Join-Path $PSScriptRoot "..\build\preview\Consysto.Nesting.Desktop.exe"))
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Exe)) { throw "No EXE: $Exe" }
$p = Start-Process -FilePath $Exe -PassThru
try {
    $deadline=(Get-Date).AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 250
        $p.Refresh()
        if ($p.HasExited) { throw "Startup failed: process exited with code $($p.ExitCode)" }
        if ($p.MainWindowHandle -ne 0 -and $p.MainWindowTitle -match 'Consysto Nesting') {
            Write-Output "PASS: Visible window '$($p.MainWindowTitle)', handle $($p.MainWindowHandle), PID $($p.Id)"
            exit 0
        }
    } while ((Get-Date) -lt $deadline)
    throw 'Startup failed: no visible main window within 12 seconds'
}
finally {
    $p.Refresh()
    if(-not $p.HasExited) {
        $p.CloseMainWindow() | Out-Null
        Start-Sleep -Milliseconds 500
        $p.Refresh()
        if(-not $p.HasExited) {Stop-Process -Id $p.Id -Force}
    }
}
