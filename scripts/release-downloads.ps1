[CmdletBinding()]
param(
    [string]$Repo = "AndreR/chipforge-studio",
    [switch]$IncludeChecksums,
    [switch]$IncludeAssetPacks,
    [int]$BarWidth = 24
)

$ErrorActionPreference = "Stop"

$headers = @{
    "User-Agent" = "ChipForgeStudio-ReleaseStats"
    "Accept"     = "application/vnd.github+json"
}

$hasGh = $null -ne (Get-Command gh -ErrorAction SilentlyContinue)
$token = if ($env:GH_TOKEN) { $env:GH_TOKEN } elseif ($env:GITHUB_TOKEN) { $env:GITHUB_TOKEN } else { $null }
if ($token) {
    $headers["Authorization"] = "Bearer $token"
}

$releases = @()
$page = 1
while ($true) {
    $endpoint = "repos/$Repo/releases?per_page=100&page=$page"
    $batch = $null
    if ($hasGh -and -not $token) {
        $json = & gh api $endpoint 2>$null
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($json)) {
            $batch = $json | ConvertFrom-Json
        }
    }
    if ($null -eq $batch) {
        $uri = "https://api.github.com/$endpoint"
        $batch = Invoke-RestMethod -Uri $uri -Headers $headers
    }
    if (-not $batch -or $batch.Count -eq 0) { break }
    $releases += $batch
    if ($batch.Count -lt 100) { break }
    $page++
}

if ($releases.Count -eq 0) {
    Write-Host "No releases found for $Repo." -ForegroundColor Yellow
    exit 0
}

function Format-Bar([int64]$Value, [int64]$MaxValue, [int]$Width) {
    if ($MaxValue -le 0 -or $Value -le 0) { return ("░" * $Width) }
    $filled = [int][Math]::Round(($Value / [double]$MaxValue) * $Width)
    if ($filled -lt 1) { $filled = 1 }
    if ($filled -gt $Width) { $filled = $Width }
    return ("█" * $filled) + ("░" * ($Width - $filled))
}

function Get-PlatformLabel([string]$AssetName) {
    if ($AssetName -match 'win-x64') { return "win-x64" }
    if ($AssetName -match 'win-arm64') { return "win-arm64" }
    if ($AssetName -match 'amd64|linux-x64') { return "linux-x64" }
    if ($AssetName -match 'arm64\.deb|linux-arm64') { return "linux-arm64" }
    if ($AssetName -match 'osx-arm64') { return "osx-arm64" }
    return "other"
}

function Test-IsAssetPack([string]$TagName) {
    return $TagName -match '^sidfont-assets-'
}

$releaseSummaries = @()
$appTotal = [int64]0
$assetPackTotal = [int64]0
$nowUtc = [DateTime]::UtcNow

foreach ($rel in $releases) {
    $assets = @($rel.assets | Where-Object {
        $IncludeChecksums -or (-not $_.name.EndsWith(".sha256", [StringComparison]::OrdinalIgnoreCase))
    })
    $sum = [int64](($assets | Measure-Object -Property download_count -Sum).Sum)
    $isAssetPack = Test-IsAssetPack $rel.tag_name
    if ($isAssetPack) {
        $assetPackTotal += $sum
    } else {
        $appTotal += $sum
    }
    $pubDate = if ($rel.published_at) { ([DateTime]$rel.published_at).ToUniversalTime() } else { $null }
    $ageDays = if ($pubDate) { [Math]::Max(1.0, ($nowUtc - $pubDate).TotalDays) } else { $null }
    $perDay = if ($ageDays) { "{0:N1}/d" -f ($sum / $ageDays) } else { "—" }

    $releaseSummaries += [PSCustomObject]@{
        Tag         = $rel.tag_name
        Kind        = if ($rel.draft) { "Draft" } elseif ($rel.prerelease) { "Pre-release" } else { "Release" }
        Category    = if ($isAssetPack) { "Asset Pack" } else { "App" }
        IsAssetPack = $isAssetPack
        Published   = if ($pubDate) { $pubDate.ToString("yyyy-MM-dd") } else { "—" }
        AgeDays     = if ($ageDays) { [int][Math]::Floor($ageDays) } else { $null }
        PerDay      = $perDay
        Downloads   = $sum
        Assets      = $assets
    }
}

$appReleases = @($releaseSummaries | Where-Object { -not $_.IsAssetPack })
$assetPacks = @($releaseSummaries | Where-Object { $_.IsAssetPack })
$maxAppDl = [int64](($appReleases | Measure-Object -Property Downloads -Maximum).Maximum)

Write-Host "`n=== ChipForge Studio Release Downloads ($Repo) ===" -ForegroundColor Cyan
Write-Host ("App releases ({0}):       {1} downloads" -f $appReleases.Count, $appTotal) -ForegroundColor White
Write-Host ("Asset packs  ({0}):       {1} downloads (excluded from app total; includes CI/auto-fetches)" -f $assetPacks.Count, $assetPackTotal) -ForegroundColor DarkGray
Write-Host ("Combined raw total:      {0} downloads`n" -f ($appTotal + $assetPackTotal)) -ForegroundColor DarkGray

Write-Host "--- App Releases Overview ---" -ForegroundColor Cyan
$overviewRows = foreach ($r in $appReleases) {
    [PSCustomObject]@{
        Version   = $r.Tag
        Type      = $r.Kind
        Published = $r.Published
        AgeDays   = if ($null -ne $r.AgeDays) { "$($r.AgeDays)d" } else { "—" }
        Rate      = $r.PerDay
        Downloads = $r.Downloads
        Chart     = Format-Bar $r.Downloads $maxAppDl $BarWidth
    }
}
$overviewRows | Format-Table -AutoSize | Out-Host

# Aggregate platform breakdown across all app releases
$allAppAssets = @($appReleases | ForEach-Object { $_.Assets })
$allPlatGroups = $allAppAssets | Group-Object { Get-PlatformLabel $_.name } | Sort-Object { -($_.Group | Measure-Object -Property download_count -Sum).Sum }
$maxAllPlatDl = [int64](($allPlatGroups | ForEach-Object { ($_.Group | Measure-Object -Property download_count -Sum).Sum } | Measure-Object -Maximum).Maximum)
Write-Host "--- App Downloads by Platform (All App Releases) ---" -ForegroundColor Cyan
$allPlatRows = foreach ($g in $allPlatGroups) {
    $pSum = [int64](($g.Group | Measure-Object -Property download_count -Sum).Sum)
    $pct = if ($appTotal -gt 0) { "{0:N1}%" -f ($pSum * 100.0 / $appTotal) } else { "0.0%" }
    [PSCustomObject]@{
        Platform  = $g.Name
        Downloads = $pSum
        Share     = $pct
        Chart     = Format-Bar $pSum $maxAllPlatDl $BarWidth
    }
}
$allPlatRows | Format-Table -AutoSize | Out-Host

$detailReleases = if ($IncludeAssetPacks) { $releaseSummaries } else { $appReleases }

foreach ($r in $detailReleases) {
    Write-Host ("--- {0} ({1}, {2}, {3}) : {4} downloads ---" -f $r.Tag, $r.Category, $r.Kind, $r.Published, $r.Downloads) -ForegroundColor DarkCyan

    $platGroups = $r.Assets | Group-Object { Get-PlatformLabel $_.name } | Sort-Object Name
    $maxPlatDl = [int64](($platGroups | ForEach-Object { ($_.Group | Measure-Object -Property download_count -Sum).Sum } | Measure-Object -Maximum).Maximum)
    $platRows = foreach ($g in $platGroups) {
        $pSum = [int64](($g.Group | Measure-Object -Property download_count -Sum).Sum)
        [PSCustomObject]@{
            Platform  = $g.Name
            Downloads = $pSum
            Chart     = Format-Bar $pSum $maxPlatDl 18
        }
    }
    $platRows | Format-Table -AutoSize | Out-Host

    $maxAssetDl = [int64](($r.Assets | Measure-Object -Property download_count -Maximum).Maximum)
    $assetRows = foreach ($a in ($r.Assets | Sort-Object @{ Expression = 'download_count'; Descending = $true }, @{ Expression = 'name'; Ascending = $true })) {
        [PSCustomObject]@{
            Asset     = $a.name
            SizeMB    = "{0:N1} MB" -f ($a.size / 1MB)
            Downloads = $a.download_count
            Chart     = Format-Bar $a.download_count $maxAssetDl 16
        }
    }
    $assetRows | Format-Table -AutoSize | Out-Host
}

if (-not $IncludeAssetPacks -and $assetPacks.Count -gt 0) {
    $maxPackDl = [int64](($assetPacks | Measure-Object -Property Downloads -Maximum).Maximum)
    Write-Host "--- Asset Packs Summary (use -IncludeAssetPacks for full breakdown) ---" -ForegroundColor DarkGray
    $packRows = foreach ($p in $assetPacks) {
        [PSCustomObject]@{
            Pack      = $p.Tag
            Published = $p.Published
            Downloads = $p.Downloads
            Chart     = Format-Bar $p.Downloads $maxPackDl $BarWidth
        }
    }
    $packRows | Format-Table -AutoSize | Out-Host
}
