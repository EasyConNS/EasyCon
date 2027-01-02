#!/usr/bin/env bash
# Build the EasyCon OpenCV ABI-v1 bridge (libeasycon_opencv) against a trusted
# native OpenCV >= 5 SDK. The resulting directory is passed to EASYCON_OPENCV_DIR.
#
# Usage: ./build.sh [opencv-prefix] [output-dir]
#   opencv-prefix defaults to `brew --prefix opencv` (headers in include/opencv5).
set -euo pipefail
PREFIX="${1:-$(brew --prefix opencv)}"
OUT="${2:-$(cd "$(dirname "$0")/../.." && pwd)/target/opencv-bridge}"
INCLUDE="$PREFIX/include/opencv5"
[ -d "$INCLUDE" ] || INCLUDE="$PREFIX/include/opencv4"
mkdir -p "$OUT"
clang++ -std=c++17 -O2 -shared -fPIC \
  -I"$INCLUDE" \
  "$(dirname "$0")/bridge.cpp" \
  -o "$OUT/libeasycon_opencv.dylib" \
  -L"$PREFIX/lib" -lopencv_core -lopencv_imgproc \
  -Wl,-rpath,"$PREFIX/lib"
echo "built $OUT/libeasycon_opencv.dylib (set EASYCON_OPENCV_DIR=$OUT)"