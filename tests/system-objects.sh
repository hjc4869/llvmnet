#!/usr/bin/env bash
# tags: core aot
# System mode's native objects (ADR-16 Level 3, SV-15): the synthetic kernels' x86-64 assembly given as a .S source, as
# an object llvmnet -c assembled, and as a member of an archive beside the program's bitcode, and a nasm kernel given as
# .asm, are linked into the image's native library (and NativeAOT's static link) and called from translated code; the
# kernels and the program share data both ways. Each must print what the native program prints. A native object that
# calls a function of the program, or references a symbol nothing defines other than weakly, is a compile error naming it, as are assembly
# and native objects in portable mode without a kernel package. Leaves (SA-15): a call that passes a function of the
# program to a native object's function is a compile error unless --native-not-leaf names it.
# The images have distinct names: one process (tests/jit-validation.sh) resolves a second lib<name>.llvmnet-host.so to the
# first one it loaded.
source "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
rm -rf "$test_output"
mkdir -p "$test_output"
cd "$test_output"
kernels="$root/tests/kernels/synthetic"
clang-22 -O1 "$kernels/program.c" "$kernels/x86_64.S" -o native
./native >native.txt
"$llvmnet" --runtime=system -O1 "$kernels/program.c" "$kernels/x86_64.S" -o source/source.dll
test -f source/libsource.llvmnet-host.so
dotnet source/source.dll kernels | diff -u native.txt -
"$llvmnet" --runtime=system -c "$kernels/x86_64.S" -o kernels.o
file kernels.o | grep -q 'ELF 64-bit LSB relocatable, x86-64'
"$llvmnet" --runtime=system -O1 -c "$kernels/program.c" -o program.o
"$llvmnet" --runtime=system -O1 program.o kernels.o -o objects/objects.dll
dotnet objects/objects.dll kernels | diff -u native.txt -
llvm-ar-22 rcs mixed.a program.o kernels.o
"$llvmnet" --runtime=system -O1 mixed.a -o archive/archive.dll
dotnet archive/archive.dll kernels | diff -u native.txt -
"$llvmnet" --runtime=system -O1 "$kernels/program.c" "$kernels/x86_64.S" --nativeaot -o aot/program >aot.log 2>&1
./aot/program kernels | diff -u native.txt -
if ldd aot/program | grep -q llvmnet-host; then printf 'FAIL: the NativeAOT executable loads the native library instead of linking it\n' >&2; exit 1; fi
printf 'PASS: assembly, objects and archive members run in system mode under the JIT and NativeAOT\n'

# Two archives whose native members have one name both reach the native library (review 1.9).
mkdir -p twin/a twin/b
printf '    .text\n    .globl twin_a\ntwin_a:\n    mov $1, %%eax\n    ret\n    .section .note.GNU-stack,"",@progbits\n' >twin/a/k.S
printf '    .text\n    .globl twin_b\ntwin_b:\n    mov $2, %%eax\n    ret\n    .section .note.GNU-stack,"",@progbits\n' >twin/b/k.S
"$llvmnet" --runtime=system -c twin/a/k.S -o twin/a/k.o
"$llvmnet" --runtime=system -c twin/b/k.S -o twin/b/k.o
llvm-ar-22 rcs twin/liba.a twin/a/k.o
llvm-ar-22 rcs twin/libb.a twin/b/k.o
printf 'int twin_a(void);\nint twin_b(void);\nint main(void) { return twin_a() * 10 + twin_b() == 12 ? 0 : 1; }\n' >twin.c
"$llvmnet" --runtime=system twin.c twin/liba.a twin/libb.a -o twin/twin.dll
dotnet twin/twin.dll
"$llvmnet" --runtime=system twin.c twin/liba.a twin/libb.a --nativeaot -o twin-aot/twin >twin-aot.log 2>&1
./twin-aot/twin
printf 'PASS: native members of one name in two archives under the JIT and NativeAOT\n'

if command -v nasm >/dev/null; then
    nasm_kernel="$root/tests/kernels/nasm"
    "$llvmnet" --runtime=system -O1 -DNK_SCALE=3 "$nasm_kernel/program.c" "$nasm_kernel/add.asm" -o nasm/nasm.dll
    test "$(dotnet nasm/nasm.dll)" = "3033 1005"
    printf 'PASS: a nasm source runs in system mode with its -D options\n'
fi

printf '    .text\n    .globl call_back\ncall_back:\n    jmp helper\n' >callback.S
printf 'int helper(void) { return 1; }\nint call_back(void);\nint main(void) { return call_back() + helper(); }\n' >callback.c
"$llvmnet" --runtime=system callback.c callback.S -o callback.dll 2>callback.err || true
grep -q 'native object callback.S calls helper, a function of the program' callback.err
printf '    .text\n    .globl uses_missing\nuses_missing:\n    mov missing_table(%%rip), %%eax\n    ret\n' >missing.S
printf 'int uses_missing(void);\nint main(void) { return uses_missing(); }\n' >missing.c
"$llvmnet" --runtime=system missing.c missing.S -o missing.dll 2>missing.err || true
grep -q 'native objects reference missing_table, which neither they, the program nor a system library defines' missing.err
"$llvmnet" -O1 "$kernels/program.c" "$kernels/x86_64.S" -o portable.dll 2>portable.err || true
grep -q 'x86_64.S is assembly, which llvmnet does not translate; portable mode calls assembled code through a native kernel package' portable.err
"$llvmnet" -O1 "$kernels/program.c" kernels.o -o portable-object.dll 2>portable-object.err || true
grep -q 'kernels.o is a native object file, such as assembled code' portable-object.err
printf 'PASS: callbacks into the program, undefined symbols and portable-mode assembly are rejected with their reasons\n'
# A native object's function with a scalar C signature is a leaf, called without .NET's GC transition (SA-15): the
# synthetic kernels' forwarders carry SuppressGCTransition. A call that passes a leaf a function of the program is a
# compile error naming both and suggesting --native-not-leaf; the option keeps the transition for the functions it
# names, so call_cb may call cb back (master aborted with exit 134), under the JIT and NativeAOT, while the object's
# other functions stay leaves.
dotnet "$checks" pinvokes source/source.dll >source.pinvokes
grep -q '^llvmnet_object_sk_add_i32 libsource.llvmnet-host.so leaf$' source.pinvokes
if grep '^llvmnet_object_' source.pinvokes | grep -qv ' leaf$'; then printf 'FAIL: a synthetic kernel keeps the GC transition\n' >&2; exit 1; fi
cat >callcb.S <<'EOF'
    .text
    .globl call_cb
call_cb:
    jmp *%rdi
    .globl add_one
add_one:
    lea 1(%rdi), %eax
    ret
    .section .note.GNU-stack,"",@progbits
EOF
printf '#include <stdio.h>\nstatic int cb(void) { return 42; }\nint call_cb(int (*)(void));\nint add_one(int);\nint main(void) { printf("%%d\\n", call_cb(cb)); return add_one(-1); }\n' >callcb.c
if "$llvmnet" --runtime=system callcb.c callcb.S -o callcb-rejected/callcb.dll 2>callcb.err; then
    printf 'FAIL: a function of the program passed to a leaf compiled\n' >&2; exit 1
fi
grep -q 'error: call_cb, a function of native object callcb.S, is passed cb, a function of the program' callcb.err
grep -q 'Link with --native-not-leaf=call_cb to keep the transition for call_cb' callcb.err
"$llvmnet" --runtime=system callcb.c callcb.S --native-not-leaf=call_cb --native-not-leaf=calb_cb -o callcb/callcb.dll 2>callcb.warn
grep -q 'warning: --native-not-leaf=calb_cb names no function of the native objects' callcb.warn
test "$(dotnet callcb/callcb.dll)" = 42
dotnet "$checks" pinvokes callcb/callcb.dll >callcb.pinvokes
grep -qx 'llvmnet_object_call_cb libcallcb.llvmnet-host.so transition' callcb.pinvokes
grep -qx 'llvmnet_object_add_one libcallcb.llvmnet-host.so leaf' callcb.pinvokes
"$llvmnet" --runtime=system callcb.c callcb.S --native-not-leaf call_cb --nativeaot -o callcb-aot/callcb >callcb-aot.log 2>&1
test "$(./callcb-aot/callcb)" = 42
if "$llvmnet" callcb.c --native-not-leaf=call_cb -o callcb-portable.dll 2>callcb-portable.err; then
    printf 'FAIL: --native-not-leaf was accepted in portable mode\n' >&2; exit 1
fi
grep -q 'native-not-leaf requires --runtime=system' callcb-portable.err
printf 'PASS: leaves skip the GC transition, a callback passed to one is rejected, and --native-not-leaf runs it under the JIT and NativeAOT\n'
# A function with another calling convention than C's (here Microsoft x64) is called through a thunk that uses it, not
# through the C forwarder (review 1.28).
printf '    .text\n    .globl msabi_add\nmsabi_add:\n    lea (%%rcx,%%rdx), %%eax\n    ret\n    .section .note.GNU-stack,"",@progbits\n' >msabi.S
printf '__attribute__((ms_abi)) int msabi_add(int, int);\nint main(void) { return msabi_add(40, 2) == 42 ? 0 : 1; }\n' >msabi.c
"$llvmnet" --runtime=system msabi.c msabi.S -o msabi/msabi.dll
dotnet msabi/msabi.dll
printf 'PASS: a native object function with the Microsoft x64 calling convention\n'
# A weak reference that nothing defines (crti's __gmon_start__) is null, and one the program defines reaches its data
# (review 1.37).
cat >weak.S <<'EOF'
    .text
    .globl weak_probe
weak_probe:
    xor %eax, %eax
    mov __gmon_start__@GOTPCREL(%rip), %rcx
    test %rcx, %rcx
    jz 1f
    or $1, %eax
1:  mov optional_table@GOTPCREL(%rip), %rcx
    test %rcx, %rcx
    jz 2f
    add 4(%rcx), %eax
2:  ret
    .weak __gmon_start__
    .weak optional_table
    .section .note.GNU-stack,"",@progbits
EOF
printf 'int optional_table[2] = {5, 6};\nint weak_probe(void);\nint main(void) { return weak_probe() == 6 ? 0 : 1; }\n' >weak.c
"$llvmnet" --runtime=system weak.c weak.S -o weak/weak.dll
dotnet weak/weak.dll
"$llvmnet" --runtime=system weak.c weak.S --nativeaot -o weak-aot/weak >weak-aot.log 2>&1
./weak-aot/weak
printf 'PASS: weak references of a native object under the JIT and NativeAOT\n'
