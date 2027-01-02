#!/bin/sh
# 清理 src 与 test 下的 .NET 编译中间产物（bin/obj）。
# 用法：sh ci/clean.sh
set -e

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"

for dir in "$ROOT_DIR/src" "$ROOT_DIR/test"; do
    find "$dir" -type d \( -name bin -o -name obj \) -prune -print -exec rm -rf {} + \
        | sed "s|^$ROOT_DIR/|removed: |"
done
echo "clean complete: src, test"
