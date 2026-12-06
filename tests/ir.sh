#!/usr/bin/env bash
# tags: core
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
output="$root/artifacts/tests/ir"
mkdir -p "$output"
for source in "$root"/tests/ir/*.ll; do
    name="$(basename "$source" .ll)"
    clang-22 "$source" -lm -lstdc++ -o "$output/$name-native"
    "$output/$name-native"
    for runtime in system portable; do
        tag_ir "$runtime" "$source" "$output/$name-$runtime.bc"
        "$llvmnet" --runtime="$runtime" "$output/$name-$runtime.bc" -o "$output/$name-$runtime.dll"
        dotnet "$output/$name-$runtime.dll"
    done
    printf 'PASS: native and CIL (system and portable) LLVM IR %s\n' "$name"
done
# LangRef semantics where clang-22's x86 backend differs: llvmnet follows LangRef, so these have no native oracle.
for source in "$root"/tests/ir/langref/*.ll; do
    name="langref-$(basename "$source" .ll)"
    for runtime in system portable; do
        tag_ir "$runtime" "$source" "$output/$name-$runtime.bc"
        "$llvmnet" --runtime="$runtime" "$output/$name-$runtime.bc" -o "$output/$name-$runtime.dll"
        dotnet "$output/$name-$runtime.dll"
    done
    printf 'PASS: CIL (system and portable) LLVM IR %s\n' "$name"
done
tag_ir portable "$root/tests/ir/rejected/used-void-return.ll" "$output/rejected.bc"
if "$llvmnet" "$output/rejected.bc" -o "$output/rejected.dll" > "$output/used-void-return.log" 2>&1; then
    printf 'FAIL: consumed return from a void definition was accepted\n' >&2
    exit 1
fi
grep -q 'Incompatible direct call signature' "$output/used-void-return.log"
# What the vector lowering cannot rewrite is an error from the translator, not an LLVM assertion (review 1.12, 1.13).
for rejected in scalable-gep:'<vscale x 4 x ptr>' wide-shift:'i256'; do
    name="${rejected%%:*}"
    tag_ir portable "$root/tests/ir/rejected/$name.ll" "$output/$name.bc"
    status=0
    "$llvmnet" "$output/$name.bc" -o "$output/$name.dll" > "$output/$name.log" 2>&1 || status=$?
    [[ "$status" -eq 1 ]] || { printf 'FAIL: %s exited with %s, not a compile error\n' "$name" "$status" >&2; cat "$output/$name.log" >&2; exit 1; }
    grep -qF "Unsupported LLVM type: ${rejected#*:}" "$output/$name.log"
done
# Link inputs must carry an ABI tag; untagged IR is rejected with guidance.
if "$llvmnet" "$root/tests/ir/switch.ll" -o "$output/untagged.dll" > "$output/untagged.log" 2>&1; then
    printf 'FAIL: untagged LLVM IR was accepted as a link input\n' >&2
    exit 1
fi
grep -q 'untagged LLVM input' "$output/untagged.log"
