#!/bin/sh
# VMN1 CVM CI build (C99; docs/VMNext.md).
# Usage: build-vm.sh [budget]   # 'budget' tolerated as no-op alias.
set -e

case "${1:-}" in ""|budget) ;; *) echo "unknown profile: $1" >&2; exit 1 ;; esac
CC="${ECSVM_CC:-${CC:-cc}}"

cd "$(dirname "$0")/../src/EasyCon.Vm/native"
if ! command -v "$CC" >/dev/null 2>&1; then
    if [ "${ECSVM_REQUIRE_CC:-0}" = "1" ]; then
        echo "FAIL: 未找到 C99 编译器 ($CC)，不能跳过原生执行验证" >&2
        exit 1
    fi
    echo "skip: 未找到 C 编译器 ($CC)，vmn-vm 构建跳过"
    exit 0
fi

"$CC" -O2 -std=c99 -Wall -Wextra -Werror -o vmn-vm vmn_vm.c vmn_main.c
echo "built: $(pwd)/vmn-vm (cc=$CC)"
sh tests/run-tests.sh "$CC" "$(pwd)/vmn-vm"
