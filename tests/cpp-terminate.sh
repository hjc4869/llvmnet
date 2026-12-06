#!/usr/bin/env bash
# tags: core aot cpp
# requires: clang++
set -euo pipefail
ulimit -c 0
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
output="$root/artifacts/tests/cpp-terminate"
mkdir -p "$output"
clang++-22 -std=c++17 -O1 "$root/tests/cpp/terminate.cpp" -o "$output/native"
clang++-22 -std=c++17 -O1 "$root/tests/cpp/terminate-constructor.cpp" -o "$output/native-constructor"
check_exit() {
    local expected="$1" log="$2" code=0
    shift 2
    timeout 30 "$@" > "$log" 2>&1 || code=$?
    if [[ "$code" != "$expected" ]]; then
        printf 'Expected exit %s, got %s: %s\n' "$expected" "$code" "$log" >&2
        return 1
    fi
}
for scenario in invoke noexcept default return throw uncaught pure recursive rethrow; do
    expected=134
    if [[ "$scenario" == invoke || "$scenario" == noexcept || "$scenario" == uncaught || "$scenario" == pure || "$scenario" == recursive || "$scenario" == rethrow ]]; then expected=73; fi
    check_exit "$expected" "$output/native-$scenario.log" "$output/native" "$scenario"
done
check_exit 73 "$output/native-constructor.log" "$output/native-constructor"
clang++-22 -std=c++14 -O1 "$root/tests/cpp/unexpected.cpp" -o "$output/native-unexpected"
check_exit 73 "$output/native-unexpected.log" "$output/native-unexpected"
for runtime in system portable; do
    target="$output/terminate-$runtime"
    "$root/bin/llvmnet" --runtime="$runtime" -std=c++17 -O1 "$root/tests/cpp/terminate.cpp" -o "$target.dll"
    "$root/bin/llvmnet" --runtime="$runtime" --nativeaot -std=c++17 -O1 "$root/tests/cpp/terminate.cpp" -o "$target-aot"
    for scenario in invoke noexcept default return throw uncaught pure recursive rethrow; do
        expected=134
        if [[ "$scenario" == invoke || "$scenario" == noexcept || "$scenario" == uncaught || "$scenario" == pure || "$scenario" == recursive || "$scenario" == rethrow ]]; then expected=73; fi
        # libc++abi's __cxa_pure_virtual and recursive __cxa_guard_acquire abort with a message instead of calling the
        # terminate handler, as libstdc++ does.
        if [[ "$runtime" == portable && ( "$scenario" == pure || "$scenario" == recursive ) ]]; then expected=134; fi
        check_exit "$expected" "$target-$scenario.log" dotnet "$target.dll" "$scenario"
        check_exit "$expected" "$target-aot-$scenario.log" "$target-aot" "$scenario"
    done
    # An exception that leaves a static constructor (BE-49).
    "$root/bin/llvmnet" --runtime="$runtime" -std=c++17 -O1 "$root/tests/cpp/terminate-constructor.cpp" -o "$target-constructor.dll"
    "$root/bin/llvmnet" --runtime="$runtime" --nativeaot -std=c++17 -O1 "$root/tests/cpp/terminate-constructor.cpp" -o "$target-constructor-aot"
    check_exit 73 "$target-constructor.log" dotnet "$target-constructor.dll"
    check_exit 73 "$target-constructor-aot.log" "$target-constructor-aot"
    # A violated dynamic exception specification (C++14) reaches std::unexpected and then the terminate handler.
    "$root/bin/llvmnet" --runtime="$runtime" -std=c++14 -O1 "$root/tests/cpp/unexpected.cpp" -o "$target-unexpected.dll"
    check_exit 73 "$target-unexpected.log" dotnet "$target-unexpected.dll"
    printf 'PASS: %s C++ terminate handlers, noexcept, uncaught exceptions (also from static constructors), pure virtual calls, recursive static initialization, rethrow without an exception, violated exception specifications and non-returning termination in JIT/NativeAOT\n' "$runtime"
done