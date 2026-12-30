#!/bin/sh
# Linux CI 的 C99 32 位包装器；ECSVM_CC 指向本文件，构建 32 位 VMN1 CVM。
exec gcc -m32 "$@"
