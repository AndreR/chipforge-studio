param(
    [string]$OutDir = "p:\GameDev\Dev\ChipForgeStudio\tools\tutorial_gen\screenshots",
    [string]$Exe = "p:\GameDev\Dev\ChipForgeStudio\src\ChipForge.Gui\bin\Release\net10.0\ChipForge.Gui.exe",
    [string]$OpenFile = "",
    [int]$Width = 1920,
    [int]$Height = 1080
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class WinCapture {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
}
"@

$existing = if ([string]::IsNullOrWhiteSpace($OpenFile)) {
    Get-Process -Name "ChipForge.Gui" -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero } | Select-Object -First 1
} else { $null }
$startedByUs = $false
$origRect = $null
$wasMinimized = $false
if ($null -ne $existing) {
    $proc = $existing
    $hwnd = $existing.MainWindowHandle
    $wasMinimized = [WinCapture]::IsIconic($hwnd)
    if ($wasMinimized) {
        [void][WinCapture]::ShowWindow($hwnd, 9) # SW_RESTORE
        Start-Sleep -Milliseconds 600
    }
    $origRect = New-Object WinCapture+RECT
    [void][WinCapture]::GetWindowRect($hwnd, [ref]$origRect)
    Write-Output "Attached to running ChipForge.Gui (PID=$($proc.Id), wasMinimized=$wasMinimized)"
} else {
    $argList = @()
    if (-not [string]::IsNullOrWhiteSpace($OpenFile)) {
        $argList = @("--new-window", "`"$OpenFile`"")
    }
    $proc = if ($argList.Count -gt 0) {
        Start-Process -FilePath $Exe -ArgumentList $argList -PassThru
    } else {
        Start-Process -FilePath $Exe -PassThru
    }
    $startedByUs = $true
    $hwnd = [IntPtr]::Zero
    for ($i = 0; $i -lt 50; $i++) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero -and $proc.MainWindowTitle -like "*ChipForge*") {
            $rect = New-Object WinCapture+RECT
            [void][WinCapture]::GetWindowRect($proc.MainWindowHandle, [ref]$rect)
            if (($rect.Right - $rect.Left) -ge 900 -and ($rect.Bottom - $rect.Top) -ge 550) {
                $hwnd = $proc.MainWindowHandle
                break
            }
        }
    }
    if ($hwnd -eq [IntPtr]::Zero) { throw "Timed out waiting for ChipForge Studio main window." }
    # Wait for initial MIDI load toast to fade cleanly
    if (-not [string]::IsNullOrWhiteSpace($OpenFile)) {
        Start-Sleep -Milliseconds 5500
    }
}

[void][WinCapture]::MoveWindow($hwnd, 80, 50, $Width, $Height, $true)
Start-Sleep -Milliseconds 1200

try {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $rbCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::RadioButton
    )
    $buttons = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $rbCond)

    $origSelected = $null
    foreach ($b in $buttons) {
        $sel = $null
        if ($b.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$sel)) {
            if ($sel.Current.IsSelected -and $null -eq $origSelected) { $origSelected = $b }
        }
    }

    function Save-Win([string]$path) {
        $rect = New-Object WinCapture+RECT
        [void][WinCapture]::GetWindowRect($hwnd, [ref]$rect)
        $w = $rect.Right - $rect.Left
        $h = $rect.Bottom - $rect.Top
        $bmp = New-Object System.Drawing.Bitmap($w, $h)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        $ok = [WinCapture]::PrintWindow($hwnd, $hdc, 2)
        $g.ReleaseHdc($hdc)
        if (-not $ok) {
            $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size($w, $h)))
        }
        $g.Dispose()
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        Write-Output "Saved $path (${w}x${h}, PrintWindow=$ok)"
    }

    $targets = @(
        @{ file = "project_view.png";     match = "^(Projekt|Project)$" },
        @{ file = "tracks_view.png";      match = "^(Spuren|Tracks)$" },
        @{ file = "arrangement_view.png"; match = "^(Arrangement|Arrange)$" },
        @{ file = "timeline_view.png";    match = "^Timeline$" },
        @{ file = "tracker_view.png";     match = "^Tracker$" },
        @{ file = "synth_view.png";       match = "^Synth$" },
        @{ file = "sidfont_view.png";     match = "^SidFont$" },
        @{ file = "tools_view.png";       match = "^(Tools|Werkzeuge)$" }
    )

    foreach ($t in $targets) {
        $hit = $null
        foreach ($b in $buttons) {
            if ($b.Current.Name -match $t.match) { $hit = $b; break }
        }
        if ($null -ne $hit) {
            $selPat = $null
            if ($hit.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selPat)) {
                $selPat.Select()
            } else {
                $invPat = $null
                if ($hit.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invPat)) {
                    $invPat.Invoke()
                }
            }
            Start-Sleep -Milliseconds 1100
            Save-Win (Join-Path $OutDir $t.file)
        } else {
            Write-Output "MISS: $($t.file) (pattern: $($t.match))"
        }
    }

    if (-not $startedByUs -and $null -ne $origSelected) {
        $selPat = $null
        if ($origSelected.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selPat)) {
            $selPat.Select()
        }
    }
}
finally {
    if (-not $startedByUs -and $null -ne $origRect) {
        [void][WinCapture]::MoveWindow(
            $hwnd,
            $origRect.Left,
            $origRect.Top,
            ($origRect.Right - $origRect.Left),
            ($origRect.Bottom - $origRect.Top),
            $true
        )
        if ($wasMinimized) { [void][WinCapture]::ShowWindow($hwnd, 6) } # SW_MINIMIZE
    }
    if ($startedByUs -and $proc -and -not $proc.HasExited) {
        $proc.CloseMainWindow() | Out-Null
        Start-Sleep -Milliseconds 800
        if (-not $proc.HasExited) { $proc.Kill() }
    }
}
