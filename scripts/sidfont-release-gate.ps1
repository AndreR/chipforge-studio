[CmdletBinding()]
param(
    [string]$Source4x = "sidfonts\Default_GM_8580_4x.sidfont",
    [string]$Target2x = "sidfonts\Default_GM_8580_2x.sidfont",
    [string]$Target1x = "sidfonts\Default_GM_8580_1x.sidfont",
    [string]$Sf2 = $(if ($env:CHIPFORGE_DEFAULT_SF2) { $env:CHIPFORGE_DEFAULT_SF2 } else { "C:\C64\SoundFonts\MuseScore_General.sf2" }),
    [double]$MinCorr = 0.85,
    [double]$MaxDeltaDb = 12.0,
    [switch]$SkipBackport,
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

try {
    if (-not (Test-Path $Sf2)) {
        throw "SoundFont nicht gefunden: '$Sf2'. Bitte per -Sf2 oder CHIPFORGE_DEFAULT_SF2 angeben."
    }

    Write-Host "==> Baue ChipForge.Cli & ChipForge.Tools (Release)..." -ForegroundColor Cyan
    dotnet build src\ChipForge.Cli\ChipForge.Cli.csproj -c Release -p:UseSharedCompilation=false -v minimal | Out-Host
    dotnet build tools\ChipForge.Tools\ChipForge.Tools.csproj -c Release -p:UseSharedCompilation=false -v minimal | Out-Host

    $cliDll = "src\ChipForge.Cli\bin\Release\net10.0\ChipForge.Cli.dll"
    $toolsDll = "tools\ChipForge.Tools\bin\Release\net10.0\ChipForge.Tools.dll"

    if (-not $SkipBackport) {
        $forceArg = if ($Force) { @("--force") } else { @() }
        Write-Host "`n==> Backport 4x -> 2x..." -ForegroundColor Cyan
        & dotnet $cliDll sidfont-backport --source $Source4x --target $Target2x --sf2 $Sf2 @forceArg
        if ($LASTEXITCODE -ne 0) { throw "Backport 4x -> 2x fehlgeschlagen." }

        Write-Host "`n==> Backport 4x -> 1x..." -ForegroundColor Cyan
        & dotnet $cliDll sidfont-backport --source $Source4x --target $Target1x --sf2 $Sf2 @forceArg
        if ($LASTEXITCODE -ne 0) { throw "Backport 4x -> 1x fehlgeschlagen." }
    }

    Write-Host "`n==> Prüfe Release-Gate-Metriken (2D-Corr >= $([math]::Round($MinCorr * 100, 1)) %, SpecΔ <= $($MaxDeltaDb.ToString('F1')) dB)..." -ForegroundColor Cyan
    $packs = @($Target1x, $Target2x, $Source4x)
    $reports = @()
    foreach ($pack in $packs) {
        $json = & dotnet $toolsDll sidfont-info $pack --json --min-corr $MinCorr --max-db $MaxDeltaDb
        if ($LASTEXITCODE -ne 0) { throw "sidfont-info fehlgeschlagen für '$pack'." }
        $reports += ($json | ConvertFrom-Json)
    }

    $lossVersions = @($reports | ForEach-Object { $_.lossVersion } | Select-Object -Unique)
    $sameLossVersion = ($lossVersions.Count -eq 1 -and -not [string]::IsNullOrWhiteSpace($lossVersions[0]))

    $allGo = $true
    $tableRows = @()

    foreach ($r in $reports) {
        $reasons = @()
        if ($r.melodicEntries -ne 128) { $reasons += "melodic=$($r.melodicEntries)/128" }
        if ($r.percussionEntries -ne 47) { $reasons += "percussion=$($r.percussionEntries)/47" }
        if ($r.sourceSf2 -ne "MuseScore_General.sf2") { $reasons += "sourceSf2=$($r.sourceSf2)" }
        if ($null -eq $r.medianSpecCorr2D -or $r.medianSpecCorr2D -lt $MinCorr) {
            $pct = if ($null -ne $r.medianSpecCorr2D) { "$([math]::Round($r.medianSpecCorr2D * 100, 1))%" } else { "n/a" }
            $reasons += "2D-Corr=$pct < $([math]::Round($MinCorr * 100, 1))%"
        }
        if ($null -eq $r.medianSpecDeltaDb -or $r.medianSpecDeltaDb -gt $MaxDeltaDb) {
            $db = if ($null -ne $r.medianSpecDeltaDb) { "$($r.medianSpecDeltaDb) dB" } else { "n/a" }
            $reasons += "SpecΔ=$db > $MaxDeltaDb dB"
        }
        if (-not $sameLossVersion) {
            $reasons += "lossVersion=$($r.lossVersion)"
        }

        $status = if ($reasons.Count -eq 0) { "GO" } else { $allGo = $false; "NO-GO: " + ($reasons -join ", ") }
        $tableRows += [PSCustomObject]@{
            Pack      = $r.file
            Speed     = "$($r.multispeed)x"
            LossVer   = $r.lossVersion
            Coverage  = "$($r.melodicEntries)/$($r.percussionEntries)/$($r.customEntries)"
            CellsVis  = "$($r.cells)/$($r.visuals)"
            SpecDelta = if ($null -ne $r.medianSpecDeltaDb) { "$($r.medianSpecDeltaDb) dB" } else { "n/a" }
            Corr2D    = if ($null -ne $r.medianSpecCorr2D) { "$([math]::Round($r.medianSpecCorr2D * 100, 1))%" } else { "n/a" }
            Status    = $status
        }
    }

    $tableRows | Format-Table -AutoSize | Out-Host

    if ($allGo) {
        Write-Host "=== RELEASE GATE: GO ===" -ForegroundColor Green
        exit 0
    }

    Write-Host "=== RELEASE GATE: NO-GO ===" -ForegroundColor Red
    Write-Host "`nKopierfähige Trainer-Listen (Instrumente unter 2D-Corr $([math]::Round($MinCorr * 100, 1))% oder über SpecΔ $MaxDeltaDb dB):" -ForegroundColor Yellow

    foreach ($r in $reports) {
        if ($r.outliers.Count -eq 0) { continue }
        Write-Host "`n--- $($r.file) ($($r.multispeed)x, $($r.outliers.Count) Ausreißer) ---" -ForegroundColor Yellow
        if (-not [string]::IsNullOrWhiteSpace($r.trainerPrograms)) {
            Write-Host "Programs: $($r.trainerPrograms)"
        }
        if (-not [string]::IsNullOrWhiteSpace($r.trainerDrums)) {
            Write-Host "Drums:    $($r.trainerDrums)"
        }

        $progFlag = if (-not [string]::IsNullOrWhiteSpace($r.trainerPrograms)) { "--programs $($r.trainerPrograms)" } else { "--programs none" }
        $drumFlag = if (-not [string]::IsNullOrWhiteSpace($r.trainerDrums)) { "--drums $($r.trainerDrums)" } else { "--drums none" }
        $packPath = switch ($r.multispeed) {
            1 { $Target1x }
            2 { $Target2x }
            default { $Source4x }
        }
        Write-Host "CLI-Trainer:" -ForegroundColor DarkCyan
        Write-Host "dotnet run --project tools\ChipForge.Tools\ChipForge.Tools.csproj -c Release -- sidfont-build --out $packPath --sf2 `"$Sf2`" --model 8580 --multispeed $($r.multispeed) --auto-trainer $progFlag $drumFlag --resume"
    }

    exit 1
}
finally {
    Pop-Location
}
