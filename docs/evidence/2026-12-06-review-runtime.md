# Evidence: the toolchain review's runtime core, numerics, C++ ABI and SIMD findings (CX-14; 2026-12-06)

Build host: Linux x86-64 (Debian 13), AMD Ryzen AI MAX+ 395, .NET runtime 10.0.15, Clang 22. ARM64: the M-series Mac
`mainmac` (macOS, .NET 10.0.14). Windows: `fluorite` (Windows 11 x64, .NET SDK 10.0.301). Branch
`claude/review-runtime-5fe3ca` from master `c965333`, commits `de10eaa` to `259773f` and this file's commit. Other
sessions' builds ran on the host throughout, so the timings below are A/B pairs run back to back on one pinned core.

## What was asked

The toolchain code review (`artifacts/toolchain-code-review.md`, untracked, line numbers for `c965333`) assigned this
item the findings in `src/LlvmNet.Runtime/` outside `Host/`: 1.55 to 1.67, the runtime halves of 2.5, 2.6 and 2.9, the
NonLocalJumps bullet of 4.12, 4.6, 4.8, the dead code of 3.2, 3.5, 3.21 and 3.22, and 5.9; 5.10 and the Simd128 clamps
of 3.24 were optional. Each finding was reproduced first; a confirmed one got a regression test, then the fix.

## Outcome by finding

| Finding | Outcome | Commit | Test |
| --- | --- | --- | --- |
| 1.55 oversized wide shifts trap | fixed | `de10eaa` | `tests/ir/wide-shifts.ll` (in `tests/ir.sh`), `WideIntegerTests.OversizedShiftsArePoisonNotATrap` |
| 1.56 guard release store, recursive initialization | fixed | `7789f62` | `tests/cpp-terminate.sh` (`recursive`), `CxxTests.GuardsInitializeOnceAcrossThreadsAndLeaveTheTable`, `AbortedGuardLetsTheNextCallerInitialize` |
| 1.57 `fmal` of an overflowing product and an infinity | fixed | `31a25c6` | `Float80Tests.FusedMultiplyAddOfAnOverflowingProductAndAnInfinityIsTheInfinity` |
| 1.58 `throw;` without an exception | fixed | `e00e286` | `tests/cpp-terminate.sh` (`rethrow`) |
| 1.59 null, `nullptr_t` and multi-level qualification pointer catches | fixed | `c659d64` | `tests/cpp/catch-clauses.cpp` (in `tests/cpp.sh`) |
| 1.60 private bases and ambiguity | fixed | `c659d64` | `tests/cpp/catch-clauses.cpp` |
| 1.61 anonymous-namespace types of two units | not reproduced: native behaves the same | | |
| 1.62 `new_handler`, sizes above `PTRDIFF_MAX`, standard exception objects | fixed | `5c2b219` | `tests/cpp/new-handler.cpp` (in `tests/cpp-nothrow.sh`), `CxxTests.SizesAboveLongMaxFailInsteadOfAllocatingOneByte` |
| 1.63 per-thread arena and `thread_local` blocks (runtime half) | fixed | `b7d980a` | `ThreadMemoryTests.SystemThreadReleasesItsArenaWhenItEnds`, `ThreadThatEndsWithoutReleasingLeavesItsMemoryToTheFinalizer` |
| 1.64 adjacent scoped-alloca chunks | fixed | `c95d573` | `ThreadMemoryTests.RestoringTheStartOfAnEmptyChunkReturnsToIt` |
| 1.65 portable `AT_UID`/`AT_GID` are 0 | fixed (portable); system mode unaffected | `3516690` | `tests/c/runtime.c` (in `tests/runtime.sh`) |
| 1.66 launcher links in parent directories, long payload line | fixed | `e5c99df`, `8100e0a` | `LaunchersTests` (Linux, macOS, Windows) |
| 1.67 empty `exception_ptr` type | fixed | `88cc732` | `CxxTests.EmptyExceptionPointerHasNoType` |
| 1.67 exception destructor that throws | fixed | `88cc732` | `CxxTests.ThrowingExceptionDestructorStillFreesTheException` |
| 1.67 `__cxa_call_unexpected` | fixed | `e00e286` | `tests/cpp/unexpected.cpp` (in `tests/cpp-terminate.sh`) |
| 1.67 Windows `argv[0]` without a launcher | fixed | `29e306a` | `ProcessRuntimeTests.ProgramNameIsInTheProgramsPathForm` (also on fluorite) |
| 1.67 funnel shift count of `i96` | not reproduced | | |
| 1.67 CPUID and XCR0 bits .NET does not use | correct within the documented contract | | |
| 1.67 `vfmaddsub` fallback NaN sign | correct within the documented contract | | |
| 2.5 ARM64 upper lanes of `*Unsafe` | not reproduced on ARM64; proposed for the owner | `c495a25` (test) | `VectorsTests.ShortLoadsAndLowerNarrowingsZeroTheUpperLanes` |
| 2.6 guard table, finalizable per-thread owners, `ProcessRuntime.Cleanup` | fixed | `7789f62`, `b7d980a` | as 1.56 and 1.63 |
| 2.9 `pthread_key` destructors | fixed (three parts); re-running `thread_local` destructors matches glibc, unchanged | `6106034` | `tests/c/threads.c` (in `tests/threads.sh`) |
| 2.9 low: `NativeCallbacks.Slot(0)`, null wrapper names, `GetOrAdd` races, `AbiContract.active` | fixed | `98d3f77` | `HostLibrariesTests.ANullFunctionHasNoThunkSlot`, `CxxTests.GlobalsAreCreatedOnceAcrossThreads` |
| 2.9 low: `ProcessRuntime.sharedCode` | unchanged, by design | | |
| 4.6 `lrint` and the rounding mode | not reproduced | | |
| 4.8 `powi` subnormals | not reproduced: native gives the same | | |
| 4.12 `_longjmp` restores the signal mask | not reproduced: glibc and musl do the same | | |
| 3.2 `VarArgs` | removed (the unit tests keep the layout) | `fca4c14` | unit tests build |
| 3.5 unused bit counters | removed | `fca4c14` | |
| 3.21 `AbiContract.Portable` | removed | `98d3f77` | |
| 3.22 null check after `NativeMemory` | removed (`Memory.Allocate`, `StackMemory.Grow` in `5c2b219`, `b7d980a`) | `fca4c14` | |
| 3.24 Simd128 clamps (optional) | replaced by saturating narrows | `eaf4ccb` | `Simd128Tests.NarrowingsSaturateLikeWebAssembly` |
| 5.9 uncached `dlsym` | fixed | `98d3f77` | `CxxTests.SystemSymbolsAreLookedUpOnce` |
| 5.10 `BigInteger` and loops in `WideInteger` (optional) | fixed | `259773f` | `WideIntegerTests.AllocationFreeHelpersMatchABigIntegerReference` |

## Fixed

**1.55.** `safe_shl(x, n)`, `n < 128 ? x << n : 0` on `__int128`, becomes `shl i128` and `select` at `-O2`; the shift ran
first and threw `ArithmeticException` for `n = 128`. LLVM makes the shift poison, which the `select` discards: the
shifts now give 0 (`ashr` the sign) at or above the width. `tests/ir/wide-shifts.ll` runs the speculated forms of
`i128` and `i96` with volatile counts in both modes.

**1.56.** System mode only (portable mode uses libc++abi's guards). The guard byte is now published with
`Volatile.Write` before the waiters are released, the gate of an initialized static leaves the table (2.6: it grew by
one object per static), and an initializer that reaches its own static again on the same thread prints libc++abi's
message and calls `std::terminate`, where `Monitor.Enter`'s reentrancy let it run the initializer twice. It is undefined
behavior ([stmt.dcl]/4): native libstdc++ throws `__gnu_cxx::recursive_init_error`, which uncaught also ends in the
terminate handler (the fixture exits 73 natively and in system mode), and libc++abi aborts (134 in portable mode).

**1.57.** `fmal(2^16000, 2^16000, -INFINITY)` returned NaN: the product overflowed to `+Inf` before the addition. An
infinite addend with a finite product is now the result (C F.10.10.1). The unit test's reference model had the same
error and was fixed with it.

**1.58 and 1.67 (`__cxa_call_unexpected`).** `throw;` outside a handler threw a CLR `InvalidOperationException`, which
`std::set_terminate` never saw; a violated dynamic exception specification (`throw(int)` in C++14) threw one too. Both
now reach `std::terminate` and the installed handler, as with libstdc++ (the fixture's handler exits 73 in native, system
and portable runs).

**1.59 and 1.60.** System-mode catch matching and `__dynamic_cast`: a null `Derived *` caught as `Base *`, `nullptr`
thrown as `std::nullptr_t` caught by any pointer handler, `int **` caught as `const int *const *` (and not as
`const int **`), private and protected bases counted toward ambiguity (a base reachable twice is not caught, one reached
only through a private base is not caught), and the same rules for `dynamic_cast` downcasts and crosscasts. Each case of
`catch-clauses.cpp` prints what native clang++ with libstdc++ prints; `docs/dev/cxx-eh-bridge.md` lists what remains
(pointer-to-member clauses).

**1.62.** System-mode `operator new` now calls `std::get_new_handler()` until memory is found and throws
`std::bad_alloc` without a handler; `operator new(SIZE_MAX / 2 + 1, std::align_val_t{64})` arrived as a negative `long`
and allocated one byte; and the bridge's own `std::bad_alloc`, `std::length_error` and the others had placeholders
without bases, so `catch (const std::exception &)` missed them, and objects without a vtable, so `what()` crashed.
`new-handler.cpp` checks the handler's calls, `nothrow` results and `what()` against native in both modes.

**1.63, 1.64 and 2.6.** `SystemThreads.Start` freed a pthread's `thread_local` blocks but not its scoped-alloca chunks
(VLAs, `setjmp`, `musttail`); now both, and `ProcessRuntime.Cleanup` too. A thread that ends without either (a native
thread in a callback, a thread-pool thread in an exported function) leaves them to a finalizable per-thread owner the GC
collects after the thread is gone (`LiveChunks`/`LiveBlocks` counters in the test). 1.64: with an allocator that places
blocks back to back, a new chunk could end exactly where the empty chunk holding a mark begins, so the mark was taken for
the new chunk and every later allocation grew the arena; reproduced only under
`LD_PRELOAD=libtcmalloc_minimal.so.4` (glibc's headers keep blocks apart). Chunks now carry a 16-byte gap.

**1.65.** Portable `getauxval(AT_UID)`, `AT_EUID`, `AT_GID` and `AT_EGID` returned 0 while `getuid()` returned 1000;
they now report the same ids. System mode passes on the kernel's vector and was not affected.

**1.66.** `/proc/self/exe` resolved links only in the last component, so a launcher reached through a linked directory
(macOS's `/tmp` to `/private/tmp`) reported the unresolved path; components are now resolved in turn, `..` after the link
before it as the kernel does, with ELOOP after 40 links. The payload's path on the launcher's second line was cut at the
first kilobyte; the launcher's head is read to the end of that line (at most 64 KiB, decoded at line boundaries). The unit
tests pass on Linux, mainmac and fluorite.

**1.67 (`exception_ptr`).** libstdc++'s `exception_ptr::__cxa_exception_type()` on an empty pointer threw; it returns
null now (native libstdc++ crashes there, so null is the safe reading). An exception whose destructor throws still frees
its memory and GC handle.

**1.67 (`argv[0]`).** A Windows program started without a launcher (`dotnet C:\...\program.dll`, a NativeAOT
`program.exe`) got `C:\...` with backslashes as `argv[0]`, while every other path it sees is `/c/...`.

**2.9 (`pthread_key`).** A key destructor that deleted a key whose destructor had not run yet and created another, which
glibc numbers as the deleted one, made system mode call the deleted key's destructor with the new key's value: native
prints `deleted=0 replacement=1`, system mode printed `deleted=1 replacement=0`. Each key's destructor is now read when
its turn comes, the rounds stop after one that calls none (glibc's loop), and keys without a destructor stay out.
Re-running `thread_local` destructors after the key destructors: glibc's `start_thread` does not (`__call_tls_dtors`, then
`__nptl_deallocate_tsd`), so the order stays.

**2.9 (low) and 3.21.** `NativeCallbacks.Slot` gave a null function a free slot, whose thunk calls nothing (the generated
caller already passes null through, so only direct callers could reach it); it now rejects 0. `__llvmnet_ext_register`
with a null name is ignored. `Cxx.Global` and the standard exceptions' vtables are created under a lock, where two
threads' first requests each allocated one and all but one leaked; `SystemAbi.Symbol` loads each library once.
`AbiContract` reads its contract with `Volatile.Read` and loses the unused `Portable`.

**5.9.** Every system-mode `sigsetjmp`, `siglongjmp` and `llvm.get.rounding` called `NativeLibrary.GetExport`.
`SystemAbi.Symbol` now caches exports (emitted code asks again whenever it takes a native variadic function's address),
and the runtime's hot calls keep theirs in a field. A probe compiled with `--runtime=system -O2`, old and new runtime
alternated four times on core 5: `sigsetjmp(buffer, 1)` 193 to 239 ns before, 60 to 78 ns after; `FLT_ROUNDS` 62 to
75 ns before, 13 to 15 ns after.

**5.10.** `llvm.smul.with.overflow.i128` built up to seven `BigInteger`s: 472 to 550 ns and 384 allocated bytes per call;
now 35 to 46 ns with `Int128.BigMul` and no allocation. Byte swap and bit reverse no longer loop per byte and per bit,
and the signed saturating sums no longer use `BigInteger`. The unit test compares all of them with a `BigInteger`
reference at widths 65, 80, 96, 100, 112, 127 and 128 on edge and random values.

**3.24.** The SIMD128 narrows (`wasm_i16x8_narrow_i32x4`, `wasm_i8x16_narrow_i16x8`, `wasm_u8x16_narrow_i16x8`) use
`Vector128.NarrowWithSaturation`: `vpackssdw` and `vpacksswb` on x64 instead of a minimum, a maximum and a truncating
narrow. The unsigned narrow still clears negative lanes first, since the unsigned saturation alone reads them as large
values (the review's suggestion would have turned -1 into 255). `tests/wasm-simd128.sh` matched WebAssembly under the
JIT and the software fallback; its NativeAOT step fails before this change, see below.

## Not reproduced or correct as documented

**1.61.** Two translation units' `namespace { struct Err {}; }` thrown in one and caught in the other: native clang++ 22
with libstdc++ catches it too, because libstdc++ compares `type_info` names unless they start with `*`, which only GCC
emits. System mode follows libstdc++ (now stated in `docs/dev/cxx-eh-bridge.md`); portable mode, with libc++abi, already
compares addresses.

**1.67 (funnel shift).** Wide values reach `Operation` normalized to their width (the `trunc` and conversions mask), so
`c % width` sees the count LLVM defines; an IR probe of `fshl`/`fshr` on `i96` with counts from a truncated `i128`
matched native in both modes.

**1.67 (CPUID, XCR0).** [x86-intrinsics.md](../user/x86-intrinsics.md#cpu-detection) promises the host's own CPUID and an
XCR0 without the AVX and AVX-512 components .NET does not use. With `DOTNET_EnableAVX2=0` a library still sees AVX2 in
leaf 7 and takes its AVX2 paths, whose helpers fall back to exact 128-bit compositions (`tests/x86-intrinsics.sh` runs
the conformance programs under that variable). XCR0 is the supported state masked by what .NET uses, and .NET itself
checks the operating system's XCR0, so a component the system did not enable is never reported.

**1.67 (`vfmaddsub` NaN sign).** The composition flips the sign of a NaN addend in the even lanes; the conformance tests
compare compositions with NaN results canonicalized, as x86-intrinsics.md states.

**4.6.** A system-mode probe with `-fno-math-errno` (so `lrint`, `llrint`, `lrintf`, `rint` and `nearbyint` are LLVM
intrinsics) printed the same as native under all four `fesetround` modes: under tier 0, FullOpts, `DOTNET_EnableSSE41=0`,
`DOTNET_EnableHWIntrinsic=0` and as NativeAOT. `Math.Round` on x64 is `roundsd` with the current-direction immediate (or
the C runtime's `nearbyint`), which follows MXCSR, and glibc's `fesetround` sets MXCSR.

**4.8.** `__builtin_powi(2.0, -1074)` and `__builtin_powif(2.0f, -149)` are 0 natively too: compiler-rt's
`__powidf2` computes `1 / x^n` the same way, and LLVM leaves `powi`'s evaluation order unspecified.

**4.12 (NonLocalJumps).** `_longjmp` to a buffer `sigsetjmp(buffer, 1)` saved restores the mask in glibc
(`_longjmp` is an alias of `__libc_siglongjmp`) and in musl (the restore is on `sigsetjmp`'s side), so the runtime's
alias matches both.

**2.9 (`sharedCode`).** The check is deliberately conservative: any shared executable mapping (CoreCLR's W^X maps are
`/memfd:doublemapper`) makes `fork` fail with `ENOSYS` rather than risk a child writing its parent's code pages. The
field is an `int` computed idempotently, so a race only computes it twice.

## 2.5: ARM64 upper lanes

`VectorsTests` keeps a vector with every upper lane set live around `Vectors.Load` of 4, 8 and 12 bytes and the 13
`NarrowLower`/`NarrowWithSaturationLower` helpers, 3,000 rounds, and checks the lanes above the result are zero. On
mainmac it passes with the default tiers, `DOTNET_TieredCompilation=0`, OSR forced
(`DOTNET_TC_OnStackReplacement_InitialCounter=10 DOTNET_OSR_HitLimit=1`) and `DOTNET_ReadyToRun=0
DOTNET_TC_QuickJitForLoops=0`. The test method's FullOpts code is `ldr d`, `ldr s`, `ldr d` + `ld1 {v.s}[2]`, `xtn`,
`sqxtn`, `uqxtn` and `fcvtn`, each of which zeroes bits 64 to 127 of its register. A probe of the two forms:

| Form | ARM64 code |
| --- | --- |
| `LoadVector64(p).ToVector128Unsafe()` | `ldr d16, [x0]` |
| `LoadVector64(p).ToVector128()` | `ldr d16, [x0]`; `mov v16.8b, v16.8b` |
| `CreateScalarUnsafe(float)` | `ldr s16, [x0]` |
| `CreateScalar(float)` | `movi v16.4s, #0`; `ldr s17, [x0]`; `ins v16.s[0], v17.s[0]` |
| `ExtractNarrowingLower(v).ToVector128Unsafe()` | `xtn v0.8b, v0.8h` |
| `ExtractNarrowingLower(v).ToVector128()` | `xtn v0.8b, v0.8h`; `mov v0.8b, v0.8b` |

The review's premise that RyuJIT elides the clear does not hold on .NET 10. Keeping the unsafe forms is the SV-34/SV-36
performance choice; it is put to the owner under [ADR-16](../plan/decisions.md#adr-16-simd-levels).

## Checks

- Unit tests: `dotnet test tests/LlvmNet.UnitTests -c Release`.
- On mainmac and fluorite: the unit-test classes this item touches (`ProcessRuntimeTests`, `LaunchersTests`,
  `VectorsTests`, `Simd128Tests`, `WideIntegerTests`, `CxxTests`, `ThreadMemoryTests`, `Float80Tests`,
  `HostLibrariesTests`): 68 of 68 on mainmac, 67 of 68 on fluorite. The failure, `TheDirectoryVariableIsSearchedFirst`,
  is older than this item: it copies a managed assembly as a "library that is not native", which Windows' loader maps as
  the PE it is and keeps locked, so the test's cleanup fails.
- Targeted suites, each under `systemd-run --user --scope -p MemoryMax=16G`: `cpp`, `cpp-terminate`, `cpp-filters`,
  `cpp-nothrow`, `exception-pointer`, `nonlocal-jumps`, `stack`, `thread-local`, `threads`, `thread-stack`, `system-abi`,
  `ir`, `math`, `runtime`, `portable`, `launcher-identity`, `ext-gen`, `ext-structs`, `extensions`.
- `tests/wasm-simd128.sh` (optional): the JIT and software comparisons pass; its NativeAOT publish of
  `tests/LlvmNet.Checks` fails on master `c965333` as here, with IL2026/IL2075 trimming errors at `Program.cs:229-234`
  (`Assembly.LoadFrom`, added in `11c8875`).
- PR gate (`tests/run.sh --tag core --tag toolchain --exclude-tag slow`, under the same cap) at `fba9eae`: 123 passed,
  0 failed, 0 timed out, in 738 s; `dotnet test tests/LlvmNet.UnitTests -c Release`: 181 of 181.

## For other sessions

- The `HostThreads.Clone` half of 1.63 (review-host-threads): its `finally` calls `StackMemory.ReleaseThread()` but not
  `ThreadStorage.Release()`. The blocks are no longer lost (the finalizer frees them), but calling it there frees them
  when the thread ends.
