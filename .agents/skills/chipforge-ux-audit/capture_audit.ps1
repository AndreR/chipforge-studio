<#
.SYNOPSIS
    Black-box UIA3 + Win32 PrintWindow visual audit capture script for ChipForge.Gui.exe.

.DESCRIPTION
    Drives the compiled ChipForge.Gui.exe purely via UIPI-safe UIAutomation patterns
    and Win32 PrintWindow(hwnd, hdc, 2) / EnumWindows without reading source code.
    Supports Empty, SplashAboutPopups, Loaded, Stage, Compact (1024x680), and
    Live Lang (DE <-> EN) verification suites, restoring Deutsch and Stage VFD=ON.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\.agents\skills\chipforge-ux-audit\capture_audit.ps1 `
        -OutDir .\audit_shots -SngFile C:\temp\01-intro.sng -MidFile C:\temp\02-settlers.mid -Suite All
#>
[CmdletBinding()]
param(
    [string]$ExePath = "",
    [string]$OutDir = "",
    [string]$SngFile = "",
    [string]$MidFile = "",
    [ValidateSet("All", "Empty", "Loaded", "Compact", "Stage", "Lang", "SplashAboutPopups")]
    [string[]]$Suite = @("All"),
    [int]$Width = 1440,
    [int]$Height = 900,
    [int]$CompactWidth = 1024,
    [int]$CompactHeight = 680,
    [switch]$NoRestoreState
)

$ErrorActionPreference = "Continue"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing

if (-not $ExePath -or $ExePath -eq "") {
    $repoRoot = Split-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) -Parent
    $ExePath = Join-Path $repoRoot "src\ChipForge.Gui\bin\Release\net10.0\ChipForge.Gui.exe"
}
if (-not (Test-Path $ExePath)) {
    throw "ChipForge.Gui.exe not found at: $ExePath"
}
if (-not $OutDir -or $OutDir -eq "") {
    $OutDir = Join-Path ([System.IO.Path]::GetTempPath()) "chipforge_ux_audit"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$win32TypeDef = @"
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

public static class ChipForgeAuditCap {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public static List<IntPtr> FindProcWindows(uint targetPid) {
        var list = new List<IntPtr>();
        EnumWindows((h, lp) => {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == targetPid && IsWindowVisible(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static void CaptureWindow(IntPtr hwnd, string path) {
        RECT r;
        GetWindowRect(hwnd, out r);
        int w = Math.Max(1, r.Right - r.Left);
        int h = Math.Max(1, r.Bottom - r.Top);
        using (var bmp = new Bitmap(w, h)) {
            using (var g = Graphics.FromImage(bmp)) {
                IntPtr hdc = g.GetHdc();
                try { PrintWindow(hwnd, hdc, 2); }
                finally { g.ReleaseHdc(hdc); }
            }
            RECT ext;
            if (DwmGetWindowAttribute(hwnd, 9, out ext, Marshal.SizeOf(typeof(RECT))) == 0) {
                int cx = Math.Max(0, ext.Left - r.Left);
                int cy = Math.Max(0, ext.Top - r.Top);
                int cw = Math.Min(w - cx, Math.Max(1, ext.Right - ext.Left));
                int ch = Math.Min(h - cy, Math.Max(1, ext.Bottom - ext.Top));
                if (cw > 0 && ch > 0 && (cx > 0 || cy > 0 || cw < w || ch < h)) {
                    using (var cropped = bmp.Clone(new Rectangle(cx, cy, cw, ch), bmp.PixelFormat)) {
                        cropped.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                        return;
                    }
                }
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}
"@
Add-Type -TypeDefinition $win32TypeDef -ReferencedAssemblies System.Drawing

function Test-Suite([string]$name) {
    return ($Suite -contains "All") -or ($Suite -contains $name)
}

function Start-AuditApp([string]$argFile, [int]$winW, [int]$winH, [string]$splashPath = "") {
    $psi = New-Object System.Diagnostics.ProcessStartInfo $ExePath
    if ($argFile -and $argFile -ne "") { $psi.Arguments = "`"$argFile`"" }
    $psi.WorkingDirectory = Split-Path $ExePath
    $p = [System.Diagnostics.Process]::Start($psi)

    $splashCaptured = ($splashPath -eq "")
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $mw = $null

    for ($i = 0; $i -lt 150; $i++) {
        Start-Sleep -Milliseconds 40
        if (-not $splashCaptured) {
            foreach ($hw in ([ChipForgeAuditCap]::FindProcWindows([uint32]$p.Id))) {
                $rc = New-Object ChipForgeAuditCap+RECT
                [ChipForgeAuditCap]::GetWindowRect($hw, [ref]$rc) | Out-Null
                $rw = $rc.Right - $rc.Left
                $rh = $rc.Bottom - $rc.Top
                if ($rw -ge 200 -and $rw -lt 850 -and $rh -ge 100 -and $rh -lt 600) {
                    Start-Sleep -Milliseconds 150
                    [ChipForgeAuditCap]::CaptureWindow($hw, $splashPath)
                    Write-Output "Captured splash ($rw x $rh) -> $splashPath"
                    $splashCaptured = $true
                    break
                }
            }
        }
        if ($i % 5 -eq 0 -or $splashCaptured) {
            $wins = $root.FindAll([System.Windows.Automation.TreeScope]::Children,
                (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)))
            foreach ($win in $wins) {
                try {
                    $r = $win.Current.BoundingRectangle
                    if ($win.Current.NativeWindowHandle -ne 0 -and $r.Width -ge 800 -and $r.Height -ge 500) {
                        $mw = $win; break
                    }
                } catch {}
            }
            if ($mw) { break }
        }
    }
    if (-not $mw) {
        if (-not $p.HasExited) { $p.Kill() }
        throw "Timed out waiting for ChipForge main window."
    }
    Start-Sleep -Milliseconds 1100
    $hwnd = [IntPtr]$mw.Current.NativeWindowHandle
    [ChipForgeAuditCap]::ShowWindow($hwnd, 9) | Out-Null
    [ChipForgeAuditCap]::MoveWindow($hwnd, 40, 40, $winW, $winH, $true) | Out-Null
    Start-Sleep -Milliseconds 700
    return @{ Proc = $p; Win = $mw; Hwnd = $hwnd }
}

function Invoke-AuditEl($el) {
    if ($null -eq $el) { return $false }
    $pat = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pat)) { $pat.Select(); return $true }
    if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pat)) { $pat.Invoke(); return $true }
    if ($el.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pat)) { $pat.Toggle(); return $true }
    return $false
}

function Get-AuditRailTabs($mw) {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::RadioButton)
    $list = @()
    foreach ($rb in $mw.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
        try {
            $r = $rb.Current.BoundingRectangle
            if ($r.Width -gt 0 -and $r.X -lt 100 -and $r.Y -ge 45 -and $r.Y -le 650) {
                $list += [PSCustomObject]@{ El = $rb; Y = $r.Y; Name = $rb.Current.Name }
            }
        } catch {}
    }
    return @($list | Sort-Object Y)
}

function Select-AuditRail($mw, [int]$idx, [int]$delayMs = 600) {
    $tabs = Get-AuditRailTabs $mw
    if ($idx -lt $tabs.Count) {
        Invoke-AuditEl $tabs[$idx].El | Out-Null
        Start-Sleep -Milliseconds $delayMs
        return $tabs[$idx].Name
    }
    return $null
}

function Find-AuditControl($mw, $ct = $null, [string]$nameRegex = $null, [string]$helpRegex = $null, [string]$aid = $null) {
    $cond = if ($ct) { New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ct) } else { [System.Windows.Automation.Condition]::TrueCondition }
    foreach ($e in $mw.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
        try {
            if ($aid -and $e.Current.AutomationId -ne $aid) { continue }
            if ($nameRegex -and ($e.Current.Name -notmatch $nameRegex)) { continue }
            if ($helpRegex -and ($e.Current.HelpText -notmatch $helpRegex)) { continue }
            if ($e.Current.BoundingRectangle.Width -gt 0) { return $e }
        } catch {}
    }
    return $null
}

function Get-AuditLangCombo($mw) {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)
    foreach ($cb in $mw.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
        try {
            $r = $cb.Current.BoundingRectangle
            if ($r.Width -eq 80 -and $r.Height -eq 24) { return $cb }
        } catch {}
    }
    return $null
}

function Set-AuditLanguage($mw, [string]$codeExact) {
    $gear = Find-AuditControl $mw ([System.Windows.Automation.ControlType]::Button) $null "Theme" $null
    $cb = Get-AuditLangCombo $mw
    if (-not $cb -and $gear) {
        Invoke-AuditEl $gear | Out-Null
        Start-Sleep -Milliseconds 500
        $cb = Get-AuditLangCombo $mw
    }
    if (-not $cb) { return $false }
    $ec = $null
    if ($cb.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$ec)) {
        $ec.Expand()
        Start-Sleep -Milliseconds 400
    }
    $ok = $false
    $liCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    foreach ($it in $mw.FindAll([System.Windows.Automation.TreeScope]::Descendants, $liCond)) {
        try {
            if ($it.Current.Name -eq $codeExact) {
                $sel = $null
                if ($it.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$sel)) {
                    $sel.Select()
                    Start-Sleep -Milliseconds 700
                    $ok = $true
                    break
                }
            }
        } catch {}
    }
    if ((Get-AuditLangCombo $mw) -ne $null -and $gear) {
        Invoke-AuditEl $gear | Out-Null
        Start-Sleep -Milliseconds 300
    }
    return $ok
}

function Trigger-PopupOrWinAndCapture($ctx, $el, [string]$outPath) {
    if (-not $el) { return $false }
    $ps = [PowerShell]::Create().AddScript({ param($elem)
        $pat = $null
        if ($elem.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pat)) { $pat.Invoke() }
    }).AddArgument($el)
    $ps.BeginInvoke() | Out-Null
    Start-Sleep -Milliseconds 700
    $gotExtra = $false
    foreach ($hw in ([ChipForgeAuditCap]::FindProcWindows([uint32]$ctx.Proc.Id))) {
        if ($hw -ne $ctx.Hwnd) {
            [ChipForgeAuditCap]::CaptureWindow($hw, $outPath)
            [ChipForgeAuditCap]::PostMessage($hw, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
            $gotExtra = $true
            Start-Sleep -Milliseconds 300
            break
        }
    }
    if (-not $gotExtra) {
        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, $outPath)
    }
    try { $ps.Dispose() } catch {}
    return $true
}

$tabSlugs = @("01_projekt", "02_spuren", "03_arrange", "04_timeline", "05_tracker", "06_synth", "07_sidfont", "08_tools")

# Ensure Deutsch baseline unless -NoRestoreState
if (-not $NoRestoreState) {
    $ctx0 = Start-AuditApp "" $Width $Height
    if ((Get-AuditRailTabs $ctx0.Win)[0].Name -ne "Projekt") { Set-AuditLanguage $ctx0.Win "DE" | Out-Null }
    if (-not $ctx0.Proc.HasExited) { $ctx0.Proc.Kill() }
    Start-Sleep -Milliseconds 400
}

if ((Test-Suite "Empty") -or (Test-Suite "SplashAboutPopups")) {
    Write-Output "=== Suite: Empty / SplashAboutPopups ==="
    $splashTarget = if (Test-Suite "SplashAboutPopups") { Join-Path $OutDir "00_splash.png" } else { "" }
    $ctx = Start-AuditApp "" $Width $Height $splashTarget

    if (Test-Suite "Empty") {
        for ($i = 0; $i -lt 8; $i++) {
            Select-AuditRail $ctx.Win $i | Out-Null
            [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir ("empty_" + $tabSlugs[$i] + ".png")))
        }
        $conBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) $null "Console|Konsole"
        if ($conBtn) {
            Invoke-AuditEl $conBtn | Out-Null; Start-Sleep -Milliseconds 450
            [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "empty_console.png"))
            Invoke-AuditEl $conBtn | Out-Null; Start-Sleep -Milliseconds 250
        }
        $helpBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) "^\?$"
        Trigger-PopupOrWinAndCapture $ctx $helpBtn (Join-Path $OutDir "empty_help_win.png") | Out-Null
        $forgeBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) "^Forge$"
        Trigger-PopupOrWinAndCapture $ctx $forgeBtn (Join-Path $OutDir "empty_forge_win.png") | Out-Null
    }

    if (Test-Suite "SplashAboutPopups") {
        $aboutBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) $null "About|Über"
        Trigger-PopupOrWinAndCapture $ctx $aboutBtn (Join-Path $OutDir "popup_about_win.png") | Out-Null
        $gearBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) $null "Theme"
        Trigger-PopupOrWinAndCapture $ctx $gearBtn (Join-Path $OutDir "popup_theme_lang.png") | Out-Null
        $hwBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) $null $null "HardwareChip"
        Trigger-PopupOrWinAndCapture $ctx $hwBtn (Join-Path $OutDir "popup_hardware_quick.png") | Out-Null
        Select-AuditRail $ctx.Win 6 | Out-Null
        $kombiBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) "Kombi|Combo"
        Trigger-PopupOrWinAndCapture $ctx $kombiBtn (Join-Path $OutDir "overlay_sidfont_combo.png") | Out-Null
        Select-AuditRail $ctx.Win 4 | Out-Null
        $scBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) $null "Tastenkürzel|Shortcuts|Shift\+F1|Umschalt\+F1"
        Trigger-PopupOrWinAndCapture $ctx $scBtn (Join-Path $OutDir "overlay_tracker_shortcuts.png") | Out-Null
    }

    if (-not $ctx.Proc.HasExited) { $ctx.Proc.Kill() }
    Start-Sleep -Milliseconds 400
}

$primaryAsset = if ($SngFile -and (Test-Path $SngFile)) { $SngFile } elseif ($MidFile -and (Test-Path $MidFile)) { $MidFile } else { "" }

if ($primaryAsset -ne "" -and ((Test-Suite "Loaded") -or (Test-Suite "Stage") -or (Test-Suite "Lang"))) {
    Write-Output "=== Suite: Loaded / Stage / Lang ($primaryAsset) ==="
    $ctx = Start-AuditApp $primaryAsset $Width $Height
    if (Test-Suite "Loaded") {
        for ($i = 0; $i -lt 8; $i++) {
            Select-AuditRail $ctx.Win $i 650 | Out-Null
            [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir ("loaded_" + $tabSlugs[$i] + ".png")))
        }
        Select-AuditRail $ctx.Win 5 | Out-Null
        $specTab = Find-AuditControl $ctx.Win $null "Spektrogramm|Spectrogram"
        if ($specTab) { Invoke-AuditEl $specTab | Out-Null; Start-Sleep -Milliseconds 600; [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "loaded_synth_spec.png")) }
        Select-AuditRail $ctx.Win 6 900 | Out-Null
        $detBtn = Find-AuditControl $ctx.Win $null "Detail"
        if ($detBtn) { Invoke-AuditEl $detBtn | Out-Null; Start-Sleep -Milliseconds 600; [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "loaded_sidfont_detail.png")); Invoke-AuditEl $detBtn | Out-Null; Start-Sleep -Milliseconds 300 }
    }

    if (Test-Suite "Stage") {
        Select-AuditRail $ctx.Win 3 | Out-Null
        $playBtn = Find-AuditControl $ctx.Win $null $null $null "PlayButton"
        if ($playBtn) {
            Invoke-AuditEl $playBtn | Out-Null; Start-Sleep -Milliseconds 900
            $stageBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) "Bühne|Stage"
            if ($stageBtn) {
                Invoke-AuditEl $stageBtn | Out-Null; Start-Sleep -Milliseconds 900
                $vfdBtn = Find-AuditControl $ctx.Win $null "^VFD$"
                if ($vfdBtn) {
                    $tp = $null
                    if ($vfdBtn.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$tp)) {
                        if ($tp.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
                            $tp.Toggle(); Start-Sleep -Milliseconds 600
                        }
                        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "stage_vfd_on.png"))
                        if ($tp.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) {
                            $tp.Toggle(); Start-Sleep -Milliseconds 600
                        }
                        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "stage_vfd_off.png"))
                        if (-not $NoRestoreState -and $tp.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
                            $tp.Toggle(); Start-Sleep -Milliseconds 300
                        }
                    } else {
                        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "stage_vfd_on.png"))
                        Invoke-AuditEl $vfdBtn | Out-Null; Start-Sleep -Milliseconds 700
                        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "stage_vfd_off.png"))
                        if (-not $NoRestoreState) { Invoke-AuditEl $vfdBtn | Out-Null; Start-Sleep -Milliseconds 300 }
                    }
                } else {
                    [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "stage_vfd_on.png"))
                }
                $exitStageBtn = Find-AuditControl $ctx.Win ([System.Windows.Automation.ControlType]::Button) "Beenden|Exit|Bühne|Stage"
                if ($exitStageBtn) { Invoke-AuditEl $exitStageBtn | Out-Null; Start-Sleep -Milliseconds 500 }
            }
            Invoke-AuditEl $playBtn | Out-Null; Start-Sleep -Milliseconds 300
        }
    }

    if (Test-Suite "Lang") {
        Set-AuditLanguage $ctx.Win "EN" | Out-Null
        foreach ($idx in @(0, 2, 3, 4, 5, 6, 7)) {
            Select-AuditRail $ctx.Win $idx 650 | Out-Null
            [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir ("lang_en_" + $tabSlugs[$idx] + ".png")))
        }
        if (-not $NoRestoreState) {
            Set-AuditLanguage $ctx.Win "DE" | Out-Null
            Select-AuditRail $ctx.Win 0 | Out-Null
        }
    }
    if (-not $ctx.Proc.HasExited) { $ctx.Proc.Kill() }
    Start-Sleep -Milliseconds 400
}

if ($MidFile -and (Test-Path $MidFile) -and ($MidFile -ne $primaryAsset) -and (Test-Suite "Loaded")) {
    Write-Output "=== Suite: MIDI Loaded ($MidFile) ==="
    $ctx = Start-AuditApp $MidFile $Width $Height
    foreach ($idx in @(0, 1, 2, 3)) {
        Select-AuditRail $ctx.Win $idx 650 | Out-Null
        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir ("mid_" + $tabSlugs[$idx] + ".png")))
    }
    if (Test-Suite "Lang") {
        Set-AuditLanguage $ctx.Win "EN" | Out-Null
        Select-AuditRail $ctx.Win 2 600 | Out-Null
        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir "mid_en_03_arrange.png"))
        if (-not $NoRestoreState) {
            Set-AuditLanguage $ctx.Win "DE" | Out-Null
            Select-AuditRail $ctx.Win 0 | Out-Null
        }
    }
    if (-not $ctx.Proc.HasExited) { $ctx.Proc.Kill() }
    Start-Sleep -Milliseconds 400
}

if (Test-Suite "Compact") {
    Write-Output "=== Suite: Compact (${CompactWidth}x${CompactHeight}) ==="
    $ctx = Start-AuditApp $primaryAsset $CompactWidth $CompactHeight
    for ($i = 0; $i -lt 8; $i++) {
        Select-AuditRail $ctx.Win $i 600 | Out-Null
        [ChipForgeAuditCap]::CaptureWindow($ctx.Hwnd, (Join-Path $OutDir ("compact_" + $tabSlugs[$i] + ".png")))
    }
    if (-not $ctx.Proc.HasExited) { $ctx.Proc.Kill() }
}

Write-Output "AUDIT_CAPTURE_COMPLETE -> $OutDir"
