[CmdletBinding()]
param(
    [string]$Repo = "AndreR/chipforge-studio",
    [switch]$IncludeChecksums,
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

$releaseSummaries = @()
$grandTotal = [int64]0

foreach ($rel in $releases) {
    $assets = @($rel.assets | Where-Object {
        $IncludeChecksums -or (-not $_.name.EndsWith(".sha256", [StringComparison]::OrdinalIgnoreCase))
    })
    $sum = [int64](($assets | Measure-Object -Property download_count -Sum).Sum)
    $grandTotal += $sum
    $releaseSummaries += [PSCustomObject]@{
        Tag        = $rel.tag_name
        Kind       = if ($rel.draft) { "Draft" } elseif ($rel.prerelease) { "Pre-release" } else { "Release" }
        Published  = if ($rel.published_at) { ([DateTime]$rel.published_at).ToString("yyyy-MM-dd") } else { "—" }
        Downloads  = $sum
        Assets     = $assets
    }
}

$maxReleaseDl = [int64](($releaseSummaries | Measure-Object -Property Downloads -Maximum).Maximum)

Write-Host "`n=== ChipForge Studio Release Downloads ($Repo) ===" -ForegroundColor Cyan
Write-Host ("Total downloads across {0} release(s): {1}`n" -f $releaseSummaries.Count, $grandTotal) -ForegroundColor White

$overviewRows = foreach ($r in $releaseSummaries) {
    [PSCustomObject]@{
        Version   = $r.Tag
        Type      = $r.Kind
        Published = $r.Published
        Downloads = $r.Downloads
        Chart     = Format-Bar $r.Downloads $maxReleaseDl $BarWidth
    }
}
$overviewRows | Format-Table -AutoSize | Out-Host

foreach ($r in $releaseSummaries) {
    Write-Host ("--- {0} ({1}, {2}) : {3} downloads ---" -f $r.Tag, $r.Kind, $r.Published, $r.Downloads) -ForegroundColor DarkCyan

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
