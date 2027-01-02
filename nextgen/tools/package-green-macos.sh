#!/usr/bin/env bash
# Assemble a self-contained ("green") native runtime for macOS, so ezcon runs with
# NO system-level OpenCV/Tesseract install. Collects the ABI bridge, OpenCV >= 5 and
# Tesseract 5 shared libraries (with transitive deps) and tessdata into one directory,
# rewriting install names to @loader_path so everything resolves beside the exe.
#
# Usage: ./package-green-macos.sh [output-dir]
#   OPENCV_PREFIX   (default: brew --prefix opencv)
#   TESSERACT_LIB   (default: brew --prefix tesseract /lib/libtesseract.dylib)
#   TESSDATA_SRC    (default: nextgen/target/tessdata; download via gh-proxy, see serve-parity-gap.md §10)
#
# Deploy: copy the output dir to <exe_dir>/native/osx-arm64/ (or osx-x64). OpenCV and
# Tesseract then resolve it automatically; no env or system install required.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
OUT="${1:-$ROOT/target/green/osx-arm64}"
OPENCV_PREFIX="${OPENCV_PREFIX:-$(brew --prefix opencv)}"
TESSERACT_LIB="${TESSERACT_LIB:-$(brew --prefix tesseract)/lib/libtesseract.dylib}"
TESSDATA_SRC="${TESSDATA_SRC:-$ROOT/target/tessdata}"
BRIDGE="$ROOT/opencv-runtime/bridge"
INCLUDE="$OPENCV_PREFIX/include/opencv5"
[ -d "$INCLUDE" ] || INCLUDE="$OPENCV_PREFIX/include/opencv4"

mkdir -p "$OUT"
DONE=" "

# Resolve a dependency reference (absolute or @rpath/) to a real file, using the
# referencing library's LC_RPATH entries (valid at build time) plus common SDK dirs.
resolve_dep() {
  local dep="$1" from="$2" r name
  case "$dep" in
    @rpath/*)
      name="${dep#@rpath/}"
      while read -r r; do
        [ -e "$r/$name" ] && { realpath "$r/$name"; return 0; }
      done < <(otool -l "$from" 2>/dev/null | awk '/cmd LC_RPATH/{getline; getline; print $2}')
      for r in /opt/homebrew/lib /opt/homebrew/opt/opencv/lib /opt/homebrew/opt/gcc/lib/gcc/current /usr/local/lib; do
        [ -e "$r/$name" ] && { realpath "$r/$name"; return 0; }
      done
      return 1 ;;
    @*) return 1 ;;
    *) realpath "$dep" ;;
  esac
}

collect() {
  local src="$1" real base dep depreal depbase
  real="$(realpath "$src")"
  base="$(basename "$real")"
  case "$DONE" in *" $base "*) return 0 ;; esac
  DONE="$DONE$base "
  if [ "$real" != "$OUT/$base" ]; then
    cp "$real" "$OUT/$base"
    chmod u+w "$OUT/$base"
  fi
  install_name_tool -id "@loader_path/$base" "$OUT/$base" 2>/dev/null || true
  while read -r dep; do
    case "$dep" in /usr/lib/*|/System/*|@loader_path/*) continue ;; esac
    depreal="$(resolve_dep "$dep" "$real")" || continue
    depbase="$(basename "$depreal")"
    collect "$depreal"
    install_name_tool -change "$dep" "@loader_path/$depbase" "$OUT/$base" 2>/dev/null || true
  done < <(otool -L "$real" | tail -n +2 | awk '{print $1}')
}

echo "==> building ABI bridge (rpath @loader_path)"
clang++ -std=c++17 -O2 -shared -fPIC -I"$INCLUDE" \
  "$BRIDGE/bridge.cpp" -o "$OUT/libeasycon_opencv.dylib" \
  -L"$OPENCV_PREFIX/lib" -lopencv_core -lopencv_imgproc \
  -Wl,-install_name,@loader_path/libeasycon_opencv.dylib -Wl,-rpath,@loader_path

echo "==> collecting OpenCV + Tesseract dylibs (transitive, @loader_path)"
collect "$OUT/libeasycon_opencv.dylib"
collect "$TESSERACT_LIB"

# The runtime resolves the canonical name (libtesseract.dylib); Homebrew symlinks it
# to the versioned real file, which `collect` copied under its real basename.
TESS_REAL="$(basename "$(realpath "$TESSERACT_LIB")")"
[ "$TESS_REAL" = "libtesseract.dylib" ] || ln -sf "$TESS_REAL" "$OUT/libtesseract.dylib"

echo "==> re-signing dylibs (ad-hoc; install_name_tool invalidates signatures on arm64)"
codesign --force --sign - "$OUT"/*.dylib 2>/dev/null || true

echo "==> copying tessdata"
mkdir -p "$OUT/tessdata"
cp "$TESSDATA_SRC"/*.traineddata "$OUT/tessdata/"

echo "==> green runtime ready: $OUT"
echo "    deploy to <exe_dir>/native/osx-arm64/ ; verify: otool -L $OUT/libeasycon_opencv.dylib"