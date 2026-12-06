#!/usr/bin/env bash
# tags: core
# Programs with more methods than the CLR allows in one type (65,535; Clang has about 146,000 functions after the link)
# load and run: the backend spreads internal methods over several Program classes (BE-47). tests/c/many-functions.py
# writes 70,000 functions that call their neighbours across the class boundaries and are all called through a table of
# function pointers (in system mode each also gets a native callback entry point), with a thread-local counter and
# calls into the C library from the last class; the program must print what the native build prints in both runtime
# modes. A library with as many functions, half of them exported (more public methods than Program has room for beside
# its share of internal ones, BE-49), is entered through its exports, which run Program's type initializer (the
# globals) before any of them; its exports fit Program, which keeps all of them, as before BE-50.
#
# A library with more exports than Program holds (66,000 functions, all exported, and two aliases) spreads them over
# Program and the classes Program01 to ProgramFF by the first byte of the SHA-256 of each name (BE-50): its classes
# must be those the generator computes by that rule, its consumer calls exports in Program and in other classes (the
# first an export whose only global's address field is past Program's, which must still see Program's type initializer
# run first), and a rebuild with one export added must leave every other export in its class.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
rm -rf "$test_output"
mkdir -p "$test_output"
python3 "$root/tests/c/many-functions.py" 70000 "$test_output/program.c"
python3 "$root/tests/c/many-functions.py" --library 70000 "$test_output/library.c" "$test_output/consumer.c"
python3 "$root/tests/c/many-functions.py" --exports 66000 "$test_output/spread.c" "$test_output/spread-consumer.c" "$test_output/spread-classes.txt"
python3 "$root/tests/c/many-functions.py" --exports 66000 "$test_output/added.c" "$test_output/added-consumer.c" "$test_output/added-classes.txt" --add-export
clang-22 -O0 "$test_output/program.c" -o "$test_output/native"
"$test_output/native" >"$test_output/native.txt"
clang-22 -O0 "$test_output/library.c" "$test_output/consumer.c" -o "$test_output/native-library"
"$test_output/native-library" >"$test_output/native-library.txt"
clang-22 -O0 "$test_output/spread.c" "$test_output/spread-consumer.c" -o "$test_output/native-spread"
"$test_output/native-spread" >"$test_output/native-spread.txt"
for runtime in portable system; do
    target="$test_output/many-$runtime"
    "$llvmnet" --runtime="$runtime" -O1 "$test_output/program.c" -o "$target.dll"
    dotnet "$checks" inspect "$target.dll" | grep -Eq 'IL-only: ([7-9][0-9]{4}|[0-9]{6,}) method bodies'
    dotnet "$target.dll" >"$target.txt"
    diff -u "$test_output/native.txt" "$target.txt"
    "$llvmnet" --runtime="$runtime" -O1 -shared -fvisibility=hidden "$test_output/library.c" -o "$test_output/Many$runtime.dll"
    # Under the limit, every export stays in Program, where it was before BE-50.
    dotnet "$checks" export-classes "$test_output/Many$runtime.dll" >"$target-classes.txt"
    [[ "$(wc -l <"$target-classes.txt")" -eq 35001 ]] && ! grep -qv ' Program$' "$target-classes.txt" ||
        { printf 'FAIL: the %s library under the limit has exports outside Program\n' "$runtime" >&2; grep -v ' Program$' "$target-classes.txt" | head >&2; exit 1; }
    "$llvmnet" --runtime="$runtime" -O1 "$test_output/consumer.c" --cil-reference "$test_output/Many$runtime.dll" -o "$target-consumer.dll"
    dotnet "$target-consumer.dll" >"$target-consumer.txt"
    diff -u "$test_output/native-library.txt" "$target-consumer.txt"
    "$llvmnet" --runtime="$runtime" -O1 -shared -fvisibility=hidden "$test_output/spread.c" -o "$test_output/Spread$runtime.dll"
    dotnet "$checks" export-classes "$test_output/Spread$runtime.dll" >"$target-spread-classes.txt"
    diff -u "$test_output/spread-classes.txt" "$target-spread-classes.txt"
    "$llvmnet" --runtime="$runtime" -O1 "$test_output/spread-consumer.c" --cil-reference "$test_output/Spread$runtime.dll" -o "$target-spread-consumer.dll"
    dotnet "$target-spread-consumer.dll" >"$target-spread-consumer.txt"
    diff -u "$test_output/native-spread.txt" "$target-spread-consumer.txt"
done
# The generator's rule puts some exports in Program and the others in further classes, and the consumer calls both.
grep -q ' Program$' "$test_output/spread-classes.txt" && grep -q ' Program[0-9A-F][0-9A-F]$' "$test_output/spread-classes.txt"
# One more export moves no other: the rebuild lists the first build's exports in the same classes.
"$llvmnet" --runtime=portable -O1 -shared -fvisibility=hidden "$test_output/added.c" -o "$test_output/Added.dll"
dotnet "$checks" export-classes "$test_output/Added.dll" >"$test_output/added-listed.txt"
diff -u "$test_output/added-classes.txt" "$test_output/added-listed.txt"
grep -v '^added_export ' "$test_output/added-listed.txt" | diff -u "$test_output/many-portable-spread-classes.txt" -
# jit-validation compiles every image the tests leave; this one repeats Spreadportable.dll.
rm "$test_output/Added.dll" "$test_output/Added.runtimeconfig.json"
printf 'PASS: programs and libraries with 70,000 functions run in both modes, and libraries over the export limit spread their exports by name\n'
