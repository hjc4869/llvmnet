#!/usr/bin/env bash
# tags: toolchain
# requires: cmake
# The native bridge built through native/CMakeLists.txt (LLVMNET_NATIVE_BUILD=cmake), as on hosts without llvm-config
# (review 1.7): LLVM's definitions reach the compiler as separate -D flags, the bridge links the LLVM shared library that
# the compiler calls instead of a second, static copy of LLVM, and it exports what the direct build exports.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
rm -rf "$test_output"
mkdir -p "$test_output"
LLVMNET_NATIVE_BUILD=cmake bash "$root/scripts/build-native.sh" "$test_output/cmake"
bash "$root/scripts/build-native.sh" "$test_output/direct"
ninja_file="$test_output/cmake/native-build/build.ninja"
grep -q -- '-D__STDC_CONSTANT_MACROS' "$ninja_file" || { printf 'FAIL: LLVM definitions are missing from the CMake build\n' >&2; exit 1; }
if grep -Eq -- '-D[A-Za-z0-9_]+="[^"]* -D' "$ninja_file"; then printf 'FAIL: LLVM definitions were passed as one quoted value\n' >&2; exit 1; fi
if [[ "$(llvm-config-22 --shared-mode)" == shared ]]; then
    ldd "$test_output/cmake/libllvmnet-llvm.so" | grep -q 'libLLVM' || { printf 'FAIL: the CMake-built bridge does not link the LLVM shared library\n' >&2; exit 1; }
    if nm -D --defined-only "$test_output/cmake/libllvmnet-llvm.so" | grep -q ' LLVMContextCreate$'; then
        printf 'FAIL: the CMake-built bridge carries its own copy of LLVM\n' >&2; exit 1
    fi
fi
exports() { nm -D --defined-only "$1" | awk '$3 ~ /^llvmnet_/ { print $3 }' | sort; }
diff -u <(exports "$test_output/direct/libllvmnet-llvm.so") <(exports "$test_output/cmake/libllvmnet-llvm.so")
printf 'PASS: the CMake build of the native bridge links the LLVM shared library with separate definitions\n'
