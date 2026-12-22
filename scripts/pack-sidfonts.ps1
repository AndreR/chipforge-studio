[CmdletBinding()]
param(
    [string]$SrcRoot = "sidfonts-src",
    [string]$OutRoot = "sidfonts",
    [string]$VisualStore = "",
    [string]$LocalBundle = "",
    [switch]$Force,
    [switch]$NoSync
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

if ([string]::IsNullOrWhiteSpace($VisualStore)) {
    $VisualStore = Join-Path ".cache" "sidfont-visuals"
}

$isWin = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)
$mutexName = if ($isWin) { "Global\ChipForgeStudio_PackSidFonts" } else { "ChipForgeStudio_PackSidFonts" }
$mutex = New-Object System.Threading.Mutex($false, $mutexName)
$hasLock = $false

try {
    try {
        $hasLock = $mutex.WaitOne([TimeSpan]::FromMinutes(5))
    }
    catch [System.Threading.AbandonedMutexException] {
        $hasLock = $true
    }
    if (-not $hasLock) {
        throw "Timed out waiting for SidFont pack lock."
    }

    if (-not (Test-Path $SrcRoot)) {
        Write-Host "No '$SrcRoot' directory found; skipping sidfont pack." -ForegroundColor DarkGray
        exit 0
    }

    $packDirs = Get-ChildItem -Path $SrcRoot -Directory | Sort-Object Name
    if ($packDirs.Count -eq 0) {
        exit 0
    }

    New-Item -ItemType Directory -Force -Path $OutRoot | Out-Null

    $toolsProj = Join-Path (Join-Path "tools" "ChipForge.Tools") "ChipForge.Tools.csproj"
    $toolsDll = Join-Path (Join-Path (Join-Path (Join-Path "tools" "ChipForge.Tools") "bin") (Join-Path "Release" "net10.0")) "ChipForge.Tools.dll"
    $toolsNeedBuild = -not (Test-Path $toolsDll)
    if (-not $toolsNeedBuild) {
        $dllTime = (Get-Item $toolsDll).LastWriteTimeUtc
        $coreDir = Join-Path "src" "ChipForge.Core"
        $toolsDir = Join-Path "tools" "ChipForge.Tools"
        $srcNewest = (Get-ChildItem -Path $coreDir, $toolsDir -Recurse -Filter "*.cs" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1)
        if ($srcNewest -and $srcNewest.LastWriteTimeUtc -gt $dllTime) {
            $toolsNeedBuild = $true
        }
    }
    if ($toolsNeedBuild) {
        Write-Host "==> Building ChipForge.Tools (Release)..." -ForegroundColor Cyan
        dotnet build $toolsProj -c Release -p:UseSharedCompilation=false --nologo -v minimal | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Failed to build ChipForge.Tools." }
    }

    $toolsTime = (Get-Item $toolsDll).LastWriteTimeUtc
    $toPack = @()
    foreach ($dir in $packDirs) {
        $manifest = Join-Path $dir.FullName "manifest.json"
        if (-not (Test-Path $manifest)) { continue }
        $outFile = Join-Path $OutRoot "$($dir.Name).sidfont"
        $needsPack = $Force -or -not (Test-Path $outFile)
        if (-not $needsPack) {
            $outTime = (Get-Item $outFile).LastWriteTimeUtc
            if ($toolsTime -gt $outTime) {
                $needsPack = $true
            }
            else {
                $newestSrc = (Get-ChildItem -Path $dir.FullName -Recurse -File | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1).LastWriteTimeUtc
                if ($newestSrc -gt $outTime) {
                    $needsPack = $true
                }
            }
        }
        if ($needsPack) {
            $toPack += [PSCustomObject]@{ Src = $dir.FullName; Out = $outFile; Name = $dir.Name }
        }
    }

    if ($toPack.Count -eq 0) {
        Write-Host "All sidfonts in '$OutRoot' are up to date." -ForegroundColor DarkGray
        exit 0
    }

    foreach ($item in $toPack) {
        $argsList = @($toolsDll, "sidfont-pack", "--src", $item.Src, "--out", $item.Out, "--visual-store", $VisualStore)
        if ($NoSync) { $argsList += "--no-sync" }
        if (-not [string]::IsNullOrWhiteSpace($LocalBundle)) { $argsList += @("--bundle", $LocalBundle) }
        & dotnet @argsList
        if ($LASTEXITCODE -ne 0) { throw "sidfont-pack failed for '$($item.Name)'." }
    }
}
finally {
    if ($hasLock) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
    Pop-Location
}
