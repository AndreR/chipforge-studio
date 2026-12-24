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

    Add-Type -AssemblyName System.IO.Compression -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue

    function ConvertTo-UtcDateTimeOffset([object]$value) {
        if ($null -eq $value) { return $null }
        if ($value -is [System.DateTimeOffset]) { return $value.ToUniversalTime() }
        if ($value -is [System.DateTime]) {
            if ($value.Kind -eq [System.DateTimeKind]::Unspecified) {
                return [System.DateTimeOffset]::new([System.DateTime]::SpecifyKind($value, [System.DateTimeKind]::Utc))
            }
            return [System.DateTimeOffset]::new($value.ToUniversalTime())
        }
        $s = [string]$value
        if ([string]::IsNullOrWhiteSpace($s)) { return $null }
        return [System.DateTimeOffset]::Parse($s, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime()
    }

    $toPack = @()
    foreach ($dir in $packDirs) {
        $manifest = Join-Path $dir.FullName "manifest.json"
        if (-not (Test-Path $manifest)) { continue }
        $outFile = Join-Path $OutRoot "$($dir.Name).sidfont"
        $needsPack = $Force -or -not (Test-Path $outFile)
        if (-not $needsPack) {
            $outTime = (Get-Item $outFile).LastWriteTimeUtc
            $newestSrc = (Get-ChildItem -Path $dir.FullName -Recurse -File | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1).LastWriteTimeUtc
            if ($newestSrc -gt $outTime) {
                $skipNewerPack = $false
                try {
                    $srcMeta = Get-Content $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
                    $fullOutPath = (Resolve-Path $outFile).Path
                    $fs = [System.IO.File]::Open($fullOutPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
                    try {
                        $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Read, $false)
                        try {
                            $mEntry = $zip.GetEntry("manifest.json")
                            if ($mEntry) {
                                $sr = New-Object System.IO.StreamReader($mEntry.Open(), [System.Text.Encoding]::UTF8)
                                try { $packMeta = $sr.ReadToEnd() | ConvertFrom-Json } finally { $sr.Dispose() }
                                $srcUtc = ConvertTo-UtcDateTimeOffset $srcMeta.updated_utc
                                $packUtc = ConvertTo-UtcDateTimeOffset $packMeta.updated_utc
                                if ($null -ne $srcUtc -and $null -ne $packUtc -and $packUtc -gt $srcUtc) {
                                    Write-Warning "Skipping pack for '$($dir.Name)': '$outFile' (updated_utc=$($packUtc.ToString('O'))) is newer than '$manifest' (updated_utc=$($srcUtc.ToString('O'))). Run 'sidfont-unpack' to preserve local training, or pass -Force to overwrite."
                                    $skipNewerPack = $true
                                }
                            }
                            else {
                                Write-Warning "Skipping pack for '$($dir.Name)': '$outFile' has no manifest.json. Pass -Force to overwrite."
                                $skipNewerPack = $true
                            }
                        }
                        finally {
                            $zip.Dispose()
                        }
                    }
                    finally {
                        $fs.Dispose()
                    }
                }
                catch {
                    Write-Warning "Skipping pack for '$($dir.Name)': could not verify manifest updated_utc for '$outFile' ($($_.Exception.Message)). Pass -Force to overwrite."
                    $skipNewerPack = $true
                }
                if (-not $skipNewerPack) {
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
