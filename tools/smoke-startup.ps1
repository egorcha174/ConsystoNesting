param([string]$Exe = (Join-Path $PSScriptRoot "..\build\preview\Consysto.Nesting.Desktop.exe"))
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Exe)) { throw "No EXE: $Exe" }
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class StartupWinProbe {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    public static string FindTitle(int pid, string match, out IntPtr hwndOut) {
        IntPtr found = IntPtr.Zero;
        string foundTitle = "";
        EnumWindows(delegate(IntPtr h, IntPtr l) {
            uint wpid; GetWindowThreadProcessId(h, out wpid);
            if (wpid == pid && IsWindowVisible(h)) {
                var sb = new StringBuilder(512);
                GetWindowText(h, sb, 512);
                string title = sb.ToString();
                if (title.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0) {
                    found = h;
                    foundTitle = title;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        hwndOut = found;
        return foundTitle;
    }
}
"@
$p = Start-Process -FilePath $Exe -PassThru
try {
    $deadline=(Get-Date).AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 250
        $p.Refresh()
        if ($p.HasExited) { throw "Startup failed: process exited with code $($p.ExitCode)" }
        $hwnd = [IntPtr]::Zero
        $title = [StartupWinProbe]::FindTitle($p.Id, 'Consysto Nesting', [ref]$hwnd)
        if ($hwnd -ne [IntPtr]::Zero) {
            Write-Output "PASS: Visible window '$title', handle $hwnd, PID $($p.Id)"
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
