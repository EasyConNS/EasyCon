# Assemble a self-contained ("green") native runtime for Windows, so ezcon runs with
# NO system-level OpenCV/Tesseract install. Builds the ABI bridge (MSVC + OpenCV >= 5
# SDK) and collects the bridge/OpenCV/Tesseract DLLs plus tessdata into one directory.
# Windows resolves DLLs beside the executable (LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR), so
# the libraries are copied flat — no install-name rewriting is needed.
#
# Usage (Developer PowerShell for VS):
#   ./package-green-windows.ps1 -OpenCvBin <opencv>/x64/vc17/bin -TesseractBin <tesseract>/bin
# Parameters:
#   -Out          output dir (default nextgen/target/green/win-x64)
#   -OpenCvBin    dir holding opencv_world5.dll (or opencv_core5/imgproc5 + deps)
#   -OpenCvLib    dir holding the OpenCV import libs for the bridge build (…/vc17/lib)
#   -TesseractBin dir holding tesseract5.dll + its dependency DLLs (leptonica, archive, …)
#   -Tessdata     dir holding *.traineddata (download via gh-proxy, serve-parity-gap.md §10)
#
# Deploy: copy the output dir to <exe_dir>/native/win-x64/. OpenCV and Tesseract then
# resolve it automatically; no env or system install required.
param(
    [string]$Out = (Join-Path $PSScriptRoot '../target/green/win-x64'),
    [string]$OpenCvBin = $env:OPENCV_BIN,
    [string]$OpenCvLib = $env:OPENCV_LIB,
    [string]$TesseractBin = $env:TESSERACT_BIN,
    [string]$Tessdata = (Join-Path $PSScriptRoot '../target/tessdata')
)
$ErrorActionPreference = 'Stop'
$bridge = Join-Path $PSScriptRoot '../opencv-runtime/bridge'
New-Item -ItemType Directory -Force -Path $Out | Out-Null

if (-not $OpenCvLib) { throw 'Provide -OpenCvLib (OpenCV import-lib dir) or set OPENCV_LIB' }
if (-not $OpenCvBin) { throw 'Provide -OpenCvBin (OpenCV DLL dir) or set OPENCV_BIN' }
if (-not $TesseractBin) { throw 'Provide -TesseractBin (tesseract5.dll dir) or set TESSERACT_BIN' }

Write-Host '==> building ABI bridge (MSVC + OpenCV >= 5)'
cmake -B (Join-Path $Out 'build') -S $bridge "-DOpenCV_DIR=$OpenCvLib"
cmake --build (Join-Path $Out 'build') --config Release
$built = Join-Path $Out 'build/Release/easycon_opencv.dll'
if (-not (Test-Path $built)) { $built = Join-Path $Out 'build/easycon_opencv.dll' }
Copy-Item $built (Join-Path $Out 'easycon_opencv.dll') -Force

Write-Host '==> collecting OpenCV + Tesseract DLLs'
Copy-Item (Join-Path $OpenCvBin '*.dll') $Out -Force
Copy-Item (Join-Path $TesseractBin '*.dll') $Out -Force

Write-Host '==> copying tessdata'
New-Item -ItemType Directory -Force -Path (Join-Path $Out 'tessdata') | Out-Null
Copy-Item (Join-Path $Tessdata '*.traineddata') (Join-Path $Out 'tessdata') -Force

Write-Host "==> green runtime ready: $Out"
Write-Host '    deploy to <exe_dir>/native/win-x64/'