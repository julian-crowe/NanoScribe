<#
.SYNOPSIS
    Fetches the pinned, verified commit of dkaraush/tinyasr (source + English & Silero VAD models)
    and places the model archives where the Android and Windows builds expect them.
#>
$ErrorActionPreference = "Stop"

$TinyAsrRepo   = "https://github.com/dkaraush/tinyasr.git"
$TinyAsrCommit = "c2e03f26442ab2e4b9e14c3919a85eede2f86d84"

$RootDir    = Split-Path -Parent $PSScriptRoot
$TinyAsrDir = Join-Path $RootDir "third_party\tinyasr"
$AssetsDir  = Join-Path $RootDir "app\src\main\assets"

Write-Host "==> Fetching dkaraush/tinyasr (pinned commit $TinyAsrCommit)..." -ForegroundColor Cyan

if (-not (Test-Path $TinyAsrDir)) {
    New-Item -ItemType Directory -Force -Path $TinyAsrDir | Out-Null
    git -C $TinyAsrDir init
    git -C $TinyAsrDir remote add origin $TinyAsrRepo
}

git -C $TinyAsrDir sparse-checkout set --no-cone `
    /src/ /include/ /Cargo.toml /LICENSE `
    /models/en-es-it-pt.tzf.gz /models/silero_vad.onnx.gz

git -C $TinyAsrDir fetch --depth 1 --filter=blob:none origin $TinyAsrCommit
git -C $TinyAsrDir checkout --force FETCH_HEAD

New-Item -ItemType Directory -Force -Path $AssetsDir | Out-Null
Copy-Item "$TinyAsrDir\models\en-es-it-pt.tzf.gz" "$AssetsDir\en-es-it-pt.tzf.gz" -Force
Copy-Item "$TinyAsrDir\models\silero_vad.onnx.gz" "$AssetsDir\silero_vad.onnx.gz" -Force

Write-Host "==> Done! tinyasr source and English + Silero VAD models are ready." -ForegroundColor Green
