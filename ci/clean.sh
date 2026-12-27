#!/bin/sh
# 清理 src 与 test 下的 .NET 编译中间产物（bin/obj）及原生 VM 构建产物。
# 用法：sh ci/clean.sh
set -e

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"

for dir in "$ROOT_DIR/src" "$ROOT_DIR/test"; do
    find "$dir" -type d \( -name bin -o -name obj \) -prune -print -exec rm -rf {} + \
        | sed "s|^$ROOT_DIR/|removed: |"
done
rm -f "$ROOT_DIR/src/EasyCon.Vm/native/ecs-vm" \
      "$ROOT_DIR/src/EasyCon.Vm/native/ecs-vm-budget" \
      "$ROOT_DIR/src/EasyCon.Vm/native/"*.o

echo "clean complete: src, test"
