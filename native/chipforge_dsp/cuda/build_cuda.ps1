$ErrorActionPreference = "Stop"

$SdkRoot = "C:\Program Files\Microsoft Visual Studio\18\Community\SDK\ScopeCppSDK\vc15"
$Nvcc = "C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v12.4\bin\nvcc.exe"

if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
    $env:PATH = "$SdkRoot\VC\bin;$SdkRoot\SDK\bin;$env:PATH"
    $env:INCLUDE = "$SdkRoot\VC\include;$SdkRoot\SDK\include\ucrt;$SdkRoot\SDK\include\um;$SdkRoot\SDK\include\shared"
    $env:LIB = "$SdkRoot\VC\lib;$SdkRoot\SDK\lib"
}

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$BuildDir = Join-Path $ScriptDir "build"
if (-not (Test-Path $BuildDir)) {
    New-Item -ItemType Directory -Path $BuildDir | Out-Null
}

Write-Host "[1/3] Compiling PTX (sm_89, IEEE-754 --ftz=false --prec-div=true --prec-sqrt=true)..."
& $Nvcc --use-local-env --ptx -arch=sm_89 -O3 --ftz=false --prec-div=true --prec-sqrt=true `
    -o (Join-Path $BuildDir "resid_fp_batch.ptx") `
    (Join-Path $ScriptDir "resid_fp_batch.cu")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/3] Checking register usage & occupancy via cubin (--ptxas-options=-v)..."
& $Nvcc --use-local-env --cubin -arch=sm_89 -O3 --ftz=false --prec-div=true --prec-sqrt=true --ptxas-options=-v `
    -o (Join-Path $BuildDir "resid_fp_batch.cubin") `
    (Join-Path $ScriptDir "resid_fp_batch.cu")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[3/3] Compiling standalone CUDA benchmark & parity suite..."
& $Nvcc --use-local-env -arch=sm_89 -O3 --ftz=false --prec-div=true --prec-sqrt=true --ptxas-options=-v `
    -std=c++17 `
    -o (Join-Path $BuildDir "resid_fp_cuda_bench.exe") `
    (Join-Path $ScriptDir "resid_fp_cuda_bench.cu")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Build succeeded."
