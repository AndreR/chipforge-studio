[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReleaseTag,
    [string]$SrcRoot = "sidfonts-src",
    [string]$VisualStore = "",
    [string]$BundleFile = "",
    [string]$Repo = "AndreR/chipforge-studio",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $RepoRoot

try {
    if ([string]::IsNullOrWhiteSpace($VisualStore)) {
        $VisualStore = Join-Path ".cache" "sidfont-visuals"
    }
    if ([string]::IsNullOrWhiteSpace($BundleFile)) {
        $BundleFile = "sidfont-visuals-$ReleaseTag.sdfvb"
    }
    $bundlePath = Join-Path ".cache" $BundleFile

    $toolsProj = Join-Path (Join-Path "tools" "ChipForge.Tools") "ChipForge.Tools.csproj"
    $toolsDll = Join-Path (Join-Path (Join-Path (Join-Path "tools" "ChipForge.Tools") "bin") (Join-Path "Release" "net10.0")) "ChipForge.Tools.dll"
    Write-Host "==> Ensuring ChipForge.Tools (Release) is up to date..." -ForegroundColor Cyan
    dotnet build $toolsProj -c Release -p:UseSharedCompilation=false --nologo -v minimal | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Failed to build ChipForge.Tools." }

    Write-Host "==> Creating .sdfvb visual bundle '$bundlePath'..." -ForegroundColor Cyan
    & dotnet $toolsDll sidfont-bundle-assets --src-root $SrcRoot --visual-store $VisualStore --out $bundlePath --release-tag $ReleaseTag
    if ($LASTEXITCODE -ne 0) { throw "sidfont-bundle-assets failed." }

    $bundleSha = (Get-FileHash -Path $bundlePath -Algorithm SHA256).Hash.ToLowerInvariant()

    if ($DryRun) {
        Write-Host "[DryRun] Bundle built (sha256=$bundleSha) without modifying visuals.lock.json or uploading." -ForegroundColor Yellow
        exit 0
    }

    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw "GitHub CLI ('gh') is required to publish release assets."
    }

    Write-Host "==> Publishing release asset '$ReleaseTag' -> '$BundleFile'..." -ForegroundColor Cyan
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = "Continue"
        gh release view $ReleaseTag --repo $Repo 2>&1 | Out-Null
        $releaseExists = ($LASTEXITCODE -eq 0)
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    if (-not $releaseExists) {
        gh release create $ReleaseTag $bundlePath --repo $Repo --prerelease --latest=false --title "SidFont Visual Assets ($ReleaseTag)" --notes "Content-addressed .sdfvb (SDFB v1) visual records for ChipForge Studio .sidfont v2 source packs (data asset release, not an app release)."
    }
    else {
        gh release upload $ReleaseTag $bundlePath --repo $Repo --clobber
    }
    if ($LASTEXITCODE -ne 0) { throw "gh release upload failed." }

    $url = "https://github.com/$Repo/releases/download/$ReleaseTag/$BundleFile"
    Write-Host "==> Verifying anonymous HTTPS download: $url" -ForegroundColor Cyan
    $resp = Invoke-WebRequest -Uri $url -Method Head -UseBasicParsing
    if ($resp.StatusCode -lt 200 -or $resp.StatusCode -ge 400) {
        throw "Asset URL returned HTTP $($resp.StatusCode)."
    }

    Write-Host "==> Upload verified (HTTP $($resp.StatusCode)); updating visuals.lock.json (sha256=$bundleSha)..." -ForegroundColor Cyan
    & dotnet $toolsDll sidfont-bundle-assets --src-root $SrcRoot --visual-store $VisualStore --out $bundlePath --release-tag $ReleaseTag --bundle-sha256 $bundleSha --update-locks-only
    if ($LASTEXITCODE -ne 0) { throw "Updating visuals.lock.json failed." }

    Write-Host "Published & verified $url (HTTP $($resp.StatusCode))." -ForegroundColor Green
}
finally {
    Pop-Location
}
