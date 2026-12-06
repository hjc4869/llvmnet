#!/usr/bin/env bash
# tags: core aot
# Aggregates through variadic calls (BE-19): structs passed in registers, in memory and after the registers are
# used up, and a byval fixed parameter; vectors of every lane type and over-aligned aggregates (BE-49): a 16-byte
# vector in one floating-point slot, 32- and 64-byte aligned arguments in memory. tests/c/varargs-aggregates.c and
# tests/c/varargs-vectors.c must print what the native build prints in both modes under JIT and NativeAOT.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
mkdir -p "$test_output"
for name in varargs-aggregates varargs-vectors; do
    source_file="$root/tests/c/$name.c"
    clang-22 -O1 "$source_file" -o "$test_output/$name-native"
    "$test_output/$name-native" >"$test_output/$name-native.txt"
    for runtime in system portable; do
        for optimization in 0 2; do
            "$llvmnet" --runtime="$runtime" -O"$optimization" "$source_file" -o "$test_output/$name-$runtime-O$optimization.dll"
            dotnet "$test_output/$name-$runtime-O$optimization.dll" >"$test_output/$name-$runtime-O$optimization.txt"
            diff -u "$test_output/$name-native.txt" "$test_output/$name-$runtime-O$optimization.txt"
        done
        "$llvmnet" --runtime="$runtime" --nativeaot -O1 "$source_file" -o "$test_output/$name-$runtime-aot" >"$test_output/$name-$runtime-aot.log"
        "$test_output/$name-$runtime-aot" >"$test_output/$name-$runtime-aot.txt"
        diff -u "$test_output/$name-native.txt" "$test_output/$name-$runtime-aot.txt"
    done
done
printf 'PASS: aggregates and vectors through variadic calls match native in both modes (JIT and NativeAOT)\n'
