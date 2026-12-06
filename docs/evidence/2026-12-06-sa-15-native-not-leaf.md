# Evidence: the leaf contract of system mode's native objects and `--native-not-leaf` (SA-15; 2026-12-06)

Build host: Linux x86-64 (Debian forky, kernel 7.3.6), AMD Ryzen AI MAX+ 395 (16 cores, 32 threads), .NET SDK 10.0.404, LLVM/Clang 22.1.8, branch `claude/ecstatic-shirley-a05ebc` from master `ae09f98`. Nothing was run on Windows or macOS: system mode is Linux x86-64 only.

## What was asked

The owner decided review 1.3 on 2026-12-06 ([ADR-16](../plan/decisions.md#adr-16-simd-levels), option 2): a native object's function whose parameters and result are scalars stays a leaf, called without .NET's GC transition; a call that passes it a function of the program is a compile error naming both and suggesting `--native-not-leaf=<symbol>`, which keeps the transition for the functions it names. Done when the `call_cb` reproducer of the [review's evidence](2026-12-06-review-native.md#13-the-gc-transition-of-native-objects) fails to compile without the option and prints 42 with it under the JIT and NativeAOT, and `tests/system-objects.sh` checks both.

## The reproducer on master

`k13.S` is `call_cb: jmp *%rdi`; `m13.c` defines `static int cb(void) { return 42; }` and prints `call_cb(cb)`.

```sh
llvmnet --runtime=system m13.c k13.S -o jit/m13.dll && dotnet jit/m13.dll
llvmnet --runtime=system m13.c k13.S --nativeaot -o aot/m13 && ./aot/m13
```

On master `ae09f98` both compile, and both print `Fatal error. Invalid Program: attempted to call a UnmanagedCallersOnly method from managed code.` and exit with 134.

## The change (`a271f22`)

- `--native-not-leaf=<symbol>` (also `--native-not-leaf <symbol>`; repeatable) is a system-mode option of the driver's table, under "Managed and native libraries". `HostInterop.Direct` still calls a native object's scalar function through its forwarder, and leaves `SuppressGCTransition` off the forwarder's P/Invoke when the option names the function, so calls and function pointers to it keep the transition under the JIT and NativeAOT.
- `HostInterop.Resolve` checks each direct call of a leaf, before the bridge cache: an argument that is a function, through aliases and constant expressions, is a compile error naming the native function, its object and the passed function, and suggesting the option. Every function counts whose pointer translated code hands native code as an `UnmanagedCallersOnly` callback, the program's own and non-variadic library functions alike; an undefined weak function (null) and a system library's variadic function (its native address) do not. The error carries the usual notes (the calling function, the source location with `-g`, the instruction):

  ```text
  llvmnet: error: call_cb, a function of native object k13.S, is passed cb, a function of the program: native objects' functions are called without .NET's GC transition, and one that calls back into the program aborts the process. Link with --native-not-leaf=call_cb to keep the transition for call_cb.
  llvmnet: note: in function 'main' (compile with -g or -gline-tables-only for source locations)
  llvmnet: note: while translating: %1 = tail call i32 @call_cb(ptr noundef nonnull @cb) #4
  ```

- A name the native objects do not define is a warning (`--native-not-leaf=calb_cb names no function of the native objects; it has no effect`, silenced by `-w`); a link without native objects ignores the option, as configure probes get the same link options; portable mode rejects it, pointing to a kernel package's `"leaf": false`.
- Not seen by the check, as [linking.md](../user/linking.md#native-objects-and-assembly-system-mode) says: a pointer passed through memory, one a registration function stores for another to call later, and a leaf called through a function pointer. These still abort at run time unless the functions that call back are named.
- `LlvmNet.Checks pinvokes <image>` lists each P/Invoke import as `leaf` (with `SuppressGCTransition`) or `transition`, for the test.

## Results

The reproducer after the change:

| Command | Result |
| --- | --- |
| `llvmnet --runtime=system m13.c k13.S -o jit/m13.dll` | exit 1, the error above |
| `llvmnet --runtime=system m13.c k13.S --native-not-leaf=call_cb -o nl/m13.dll`, `dotnet nl/m13.dll` | `42`, exit 0 |
| `llvmnet --runtime=system m13.c k13.S --native-not-leaf call_cb --nativeaot -o nlaot/m13`, `./nlaot/m13` | `42`, exit 0 |
| `llvmnet m13.c --native-not-leaf=call_cb -o p.dll` | exit 2, `--native-not-leaf requires --runtime=system; ...` |
| `call_cb((int (*)(void))getpid)` | exit 1, `call_cb, a function of native object k13.S, is passed a pointer to getpid, which native code calls through the program: ...` |
| `call_cb(printf)` (variadic, passed as its native address) | compiles; no callback into the program |
| C++ `call_cb(cb)` with `-g` | the error at `cxx.cc:3:21`, naming `cb()` |
| `call_cb((long)cb)` at `-O0` (a `ptrtoint` constant expression) | the error |

`tests/system-objects.sh` (new part, all under one test):

- The synthetic kernels' forwarders (`sk_add_i32`, `sk_count`, `sk_dot_f64`, `sk_weighted`) are `leaf` in `source/source.dll`; the thunks (`llvmnet_host_*`) keep the transition, as before.
- `callcb.S` defines `call_cb` and `add_one`; `callcb.c` prints `call_cb(cb)` and returns `add_one(-1)`. Without the option the link fails with the error naming `call_cb`, `callcb.S` and `cb` and suggesting `--native-not-leaf=call_cb`. With `--native-not-leaf=call_cb --native-not-leaf=calb_cb` it warns about `calb_cb`, prints `42` under the JIT, and `pinvokes` shows `llvmnet_object_call_cb ... transition` and `llvmnet_object_add_one ... leaf`. With `--native-not-leaf call_cb --nativeaot` the executable prints `42`. Portable mode rejects the option.
- On master the new part fails where it expects the error: the call compiles.

`tests/LlvmNet.UnitTests` `DriverTests`: 71 of 71, with the new cases (portable mode and an empty value rejected; both spellings and repeats collected).

PR gate (`tests/run.sh --tag core --tag toolchain --exclude-tag slow`, in a 16 GB scope, no other gate running): 125 passed, 0 failed, 0 timed out, 0 skipped in 811 s (`system-objects` 21 s, `driver-reference` 0 s).

## Not changed

- The cost of the transition measured for the decision (about 1.7 ns a call as NativeAOT, 0.3 ns under the JIT) applies only to the functions the option names; the synthetic and nasm kernels of the tests need no option and stay leaves.
- `docs/plan/README.md`'s progress list still names SA-15 among the owner's decisions; the session that merges SA-15, LC-36 and BE-50 updates it, which keeps this branch clear of their edits.
