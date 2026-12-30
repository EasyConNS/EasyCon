#!/bin/sh
# VMN1 C self-tests: in-memory interpreter assertions + CLI trace smoke test.
# Usage: run-tests.sh [CC] [VM_BIN]
set -e
DIR="$(cd "$(dirname "$0")/.." && pwd)"
CC="${1:-${ECSVM_CC:-${CC:-cc}}}"
VM_BIN="${2:-$DIR/vmn-vm}"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' 0

"$CC" -O2 -std=c99 -Wall -Wextra -Werror \
    -o "$TMP/vmn_selftest" "$DIR/tests/vmn_selftest.c" "$DIR/vmn_vm.c"
"$TMP/vmn_selftest"
"$TMP/vmn_selftest" --emit "$TMP/smoke.vmn"

"$VM_BIN" run "$TMP/smoke.vmn" --print --trace > "$TMP/stdout" 2> "$TMP/stderr"
cat > "$TMP/expected" <<'EOF'
KEY 3 100
WAIT 50
STICK 0 128 128
AMIIBO 3
EOF
diff -u "$TMP/expected" "$TMP/stderr"
test ! -s "$TMP/stdout"

if "$VM_BIN" run "$TMP/smoke.vmn" --max-steps 2 > /dev/null 2> "$TMP/steps.err"; then
    echo "FAIL: --max-steps 2 should fail" >&2
    exit 1
fi
grep -q "step limit" "$TMP/steps.err"
echo "vmn self-tests: OK"
