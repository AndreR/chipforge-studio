param(
    [switch]$Native,
    [switch]$SkipCopy
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Manifest = Join-Path $ScriptDir "Cargo.toml"

if (-not (Get-Command link.exe -ErrorAction SilentlyContinue)) {
    $SdkRoot = "C:\Program Files\Microsoft Visual Studio\18\Community\SDK\ScopeCppSDK\vc15"
    if (Test-Path "$SdkRoot\VC\bin\link.exe") {
        $env:PATH = "$SdkRoot\VC\bin;$SdkRoot\SDK\bin;$env:PATH"
        $env:INCLUDE = "$SdkRoot\VC\include;$SdkRoot\SDK\include\ucrt;$SdkRoot\SDK\include\um;$SdkRoot\SDK\include\shared"
        $env:LIB = "$SdkRoot\VC\lib;$SdkRoot\SDK\lib"
    }
}

if ($Native) {
    $env:RUSTFLAGS = "-C target-cpu=native"
    $TargetDir = Join-Path $ScriptDir "target\native"
    cargo +stable-x86_64-pc-windows-msvc build --manifest-path $Manifest --release --target-dir $TargetDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $DllPath = Join-Path $TargetDir "release\chipforge_dsp.dll"
    $DestName = "chipforge_dsp_native.dll"
} else {
    cargo +stable-x86_64-pc-windows-msvc build --manifest-path $Manifest --release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $DllPath = Join-Path $ScriptDir "target\release\chipforge_dsp.dll"
    $DestName = "chipforge_dsp.dll"
}

if (-not $SkipCopy -and (Test-Path $DllPath)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $ScriptDir)
    foreach ($destDir in @(
        (Join-Path $RepoRoot "tools\ChipForge.Tools\bin\Debug\net10.0"),
        (Join-Path $RepoRoot "src\ChipForge.Gui\bin\Debug\net10.0")
    )) {
        if (Test-Path $destDir) {
            Copy-Item $DllPath (Join-Path $destDir $DestName) -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "Built $DllPath"
