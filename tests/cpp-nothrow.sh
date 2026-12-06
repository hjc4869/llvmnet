#!/usr/bin/env bash
# tags: core aot cpp
# requires: clang++
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
output="$root/artifacts/tests/cpp-nothrow"
mkdir -p "$output"
clang++-22 -std=c++14 -O1 "$root/tests/cpp/nothrow.cpp" -o "$output/native"
"$output/native" > "$output/native.txt"
for runtime in system portable; do
    target="$output/nothrow-$runtime"
    "$root/bin/llvmnet" --runtime="$runtime" -std=c++14 -O1 "$root/tests/cpp/nothrow.cpp" -o "$target.dll"
    dotnet "$target.dll" > "$target.txt"
    diff -u "$output/native.txt" "$target.txt"
    "$root/bin/llvmnet" --runtime="$runtime" --nativeaot -std=c++14 -O1 "$root/tests/cpp/nothrow.cpp" -o "$target-aot"
    "$target-aot" > "$target-aot.txt"
    diff -u "$output/native.txt" "$target-aot.txt"
    printf 'PASS: %s nothrow allocation, failure and constructor cleanup in JIT/NativeAOT\n' "$runtime"
done
# operator new's new_handler loop, sizes above SIZE_MAX / 2, and the runtime's standard exceptions (review 1.62).
clang++-22 -std=c++17 -O1 "$root/tests/cpp/new-handler.cpp" -o "$output/new-handler-native"
"$output/new-handler-native" > "$output/new-handler-native.txt"
for runtime in system portable; do
    "$root/bin/llvmnet" --runtime="$runtime" -std=c++17 -O1 "$root/tests/cpp/new-handler.cpp" -o "$output/new-handler-$runtime.dll"
    dotnet "$output/new-handler-$runtime.dll" > "$output/new-handler-$runtime.txt"
    diff -u "$output/new-handler-native.txt" "$output/new-handler-$runtime.txt"
done
printf 'PASS: new_handler, oversized and aligned allocation failure and std::exception handlers in both modes\n'
