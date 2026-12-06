#!/usr/bin/env bash
# tags: toolchain aot
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
output="$root/artifacts/tests/system-abi"
mkdir -p "$output"
for fixture in runtime io threads posix; do
    "$root/bin/llvmnet" --runtime=system -O1 "$root/tests/c/$fixture.c" -o "$output/$fixture"
    case "$fixture" in
        runtime) "$output/$fixture" payload ;;
        io) "$output/$fixture" "$output/file.bin" ;;
        posix) "$output/$fixture" "$output/directory" ;;
        *) "$output/$fixture" ;;
    esac
done
clang-22 -shared -fPIC -O1 "$root/tests/c/system-library.c" -o "$output/libexternal.so"
"$root/bin/llvmnet" --runtime=system --system-library "$output/libexternal.so" \
    "$root/tests/c/system-library-client.c" -o "$output/external-client"
"$output/external-client"
"$root/bin/llvmnet" --runtime=system --nativeaot --system-library "$output/libexternal.so" \
    "$root/tests/c/system-library-client.c" -o "$output/external-client-aot"
# A library named by a relative path links as the file it names (TC-26, review 1.19).
(cd "$output" && "$root/bin/llvmnet" --runtime=system --system-library ./libexternal.so \
    "$root/tests/c/system-library-client.c" -o relative-client)
"$output/relative-client"
"$output/external-client-aot"
# A byval argument through a pointer to native code is rejected, never passed as a pointer to the copy (BE-49).
for client in external-client external-client-aot; do
    if "$output/$client" byval > "$output/$client-byval.log" 2>&1; then
        printf 'FAIL: %s passed a byval argument through a native pointer\n' "$client" >&2
        exit 1
    fi
    grep -q 'Indirect native aggregate calls are not supported' "$output/$client-byval.log"
done
"$root/bin/llvmnet" --runtime=system -c "$root/tests/c/link-main.c" -o "$output/system.o"
"$root/bin/llvmnet" -c "$root/tests/c/link-library.c" -o "$output/compat.o"
if "$root/bin/llvmnet" --runtime=system "$output/system.o" "$output/compat.o" -o "$output/mixed" 2>"$output/mismatch.log"; then
    printf 'FAIL: incompatible ABI modes were linked\n' >&2
    exit 1
fi
grep -q 'ABI mismatch' "$output/mismatch.log"
printf 'PASS: system libc/stdio, native varargs, qsort and pthread callbacks, narrow integers through native pointers and callbacks, byval varargs, calls through cast pointers, OS mappings, and ABI-mix rejection\n'