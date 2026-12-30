#!/bin/sh
# VMN1 CVM local build (C99, MCU-port target; docs/VMNext.md).
set -e
cd "$(dirname "$0")"
CC="${ECSVM_CC:-${CC:-cc}}"
"$CC" -O2 -std=c99 -Wall -Wextra -Werror -o vmn-vm vmn_vm.c vmn_main.c
echo "built: $(pwd)/vmn-vm"
