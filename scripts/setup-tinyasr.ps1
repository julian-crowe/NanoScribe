<#
.SYNOPSIS
    Fetches the pinned, verified commit of dkaraush/tinyasr (source + English & Silero VAD models)
    and pinned ggml-org/llama.cpp b13852 (source for Android NDK + win-x64 CPU runtime DLLs for Windows 11).
#>
$ErrorActionPreference = "Stop"

$RootDir       = Split-Path -Parent $PSScriptRoot
$TinyAsrRepo   = "https://github.com/dkaraush/tinyasr.git"
$TinyAsrCommit = (Get-Content (Join-Path $RootDir "TINYASR_COMMIT") -Raw).Trim()
$LlamaCppRepo  = "https://github.com/ggml-org/llama.cpp.git"
$LlamaCppTag   = "b13852"
$LlamaWinUrl   = "https://github.com/ggml-org/llama.cpp/releases/download/$LlamaCppTag/llama-$LlamaCppTag-bin-win-cpu-x64.zip"

$TinyAsrDir  = Join-Path $RootDir "third_party\tinyasr"
$LlamaCppDir = Join-Path $RootDir "third_party\llama.cpp"
$LlamaWinDir = Join-Path $RootDir "third_party\llama-win-x64"
$AssetsDir   = Join-Path $RootDir "app\src\main\assets"

Write-Host "==> Fetching dkaraush/tinyasr (pinned commit $TinyAsrCommit)..." -ForegroundColor Cyan

if (-not (Test-Path $TinyAsrDir)) {
    New-Item -ItemType Directory -Force -Path $TinyAsrDir | Out-Null
    git -C $TinyAsrDir init
    git -C $TinyAsrDir remote add origin $TinyAsrRepo
}

git -C $TinyAsrDir sparse-checkout set --no-cone `
    /src/ /include/ /Cargo.toml /LICENSE `
    /models/en.tzf.gz /models/silero_vad.onnx.gz /models/tinypar.tpar.gz

git -C $TinyAsrDir fetch --depth 1 --filter=blob:none origin $TinyAsrCommit
git -C $TinyAsrDir checkout --force FETCH_HEAD

New-Item -ItemType Directory -Force -Path $AssetsDir | Out-Null
Copy-Item "$TinyAsrDir\models\en.tzf.gz" "$AssetsDir\en.tzf.gz" -Force
Copy-Item "$TinyAsrDir\models\silero_vad.onnx.gz" "$AssetsDir\silero_vad.onnx.gz" -Force
Copy-Item "$TinyAsrDir\models\tinypar.tpar.gz" "$AssetsDir\tinypar.tpar.gz" -Force

Write-Host "==> Fetching ggml-org/llama.cpp source (pinned tag $LlamaCppTag)..." -ForegroundColor Cyan
if (-not (Test-Path "$LlamaCppDir\CMakeLists.txt")) {
    if (Test-Path $LlamaCppDir) { Remove-Item -Recurse -Force $LlamaCppDir }
    git clone --depth 1 --branch $LlamaCppTag $LlamaCppRepo $LlamaCppDir
}

Write-Host "==> Fetching ggml-org/llama.cpp win-x64 CPU runtime ($LlamaCppTag)..." -ForegroundColor Cyan
if (-not (Test-Path "$LlamaWinDir\llama.dll")) {
    New-Item -ItemType Directory -Force -Path $LlamaWinDir | Out-Null
    $zipPath = Join-Path $LlamaWinDir "llama-$LlamaCppTag-bin-win-cpu-x64.zip"
    Invoke-WebRequest -Uri $LlamaWinUrl -OutFile $zipPath
    Expand-Archive -Path $zipPath -DestinationPath $LlamaWinDir -Force
    Remove-Item $zipPath -Force
}

Write-Host "==> Done! tinyasr, llama.cpp ($LlamaCppTag), and English + Silero VAD models are ready." -ForegroundColor Green
