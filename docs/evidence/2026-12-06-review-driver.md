# Evidence: the toolchain code review's findings in the driver, its CLI and the build integration (TC-26; 2026-12-06)

Build host: Linux x86-64 (Debian, kernel 7.3), .NET SDK 10.0.404, LLVM/Clang/Flang 22.1.8 (Debian), Meson 1.12.1; branch `claude/review-driver-10c88d` from master `c965333`. Windows 11 (fluorite) and macOS ARM64 (mainmac) over SSH for the host-specific findings.

## What was asked

A code review of the toolchain (master `c965333`; the review file is not in the repository) listed findings across the compiler, the runtime and the native bridge. This branch takes those in the driver (`Driver.cs` outside the link pipeline, `DriverOptions.cs`, `FrontendOptions.cs`), `Toolchain.cs`, `PortableAbi.cs`, `Extensions.cs`, `KernelPackages.cs`, `Program.cs`, `bin/`, `cmake/` and `meson/`. Each finding was reproduced first; a confirmed one got a regression test, a fix and a commit naming it; one that did not reproduce, or that is the documented behavior, is recorded below with the reason.

## Fixed

| Finding | What failed (reproduced on `c965333`) | Commit | Test |
| --- | --- | --- | --- |
| 1.5 | `-pthread`, `-stdlib=`, `-mtune=`: system mode dropped them with portable mode's note, portable mode forwarded them | `c83e518` | `DriverTests.ModeSpecificFrontendOptionsFollowTheirHelp` |
| 1.11 | `-Xarch_x86_64 -Wall` reached Clang as `-Xarch_x86_64 x86_64-Wall` | `5107355` | `DriverTests.JoinedAndSeparateOptionsAreForwardedAsGiven` |
| 1.16 | `Toolchain.Capture` read standard error to its end first: a child writing 1 MiB to standard output blocked both | `75d68b5` | `ToolchainTests.CaptureReadsBothStreamsTogether` (blocked for its minute before the fix) |
| 1.17 | `LLVMNET_DRIVER=flang llvmnet-clang` ran `flang-22`, also through `llvmnet-clang.cmd` on fluorite | `a61cecb` | `tests/driver.sh` |
| 1.18 | A Fortran source through `llvmnet-clang++`: `flang-22: unknown argument '-module-dir'` (Flang got `--driver-mode=g++`) | `0fdc22d` | `tests/driver.sh` (`-c` and `-E`) |
| 1.19 | `--system-library ./libfoo.so` reached the bridge's link as `-l:./libfoo.so` | `0798654` | `DriverTests.SystemLibraryPathsAreMadeFull`, `tests/system-abi.sh` |
| 1.20 | `__x86_64`, `__k8`, `__k8__`, `__tune_k8__`, `__SEG_FS`, `__SEG_GS`, `__seg_fs`, `__seg_gs` predefined at the portable baseline (also TC-22) | `0e3082f` | `tests/x86-intrinsics.sh`; `abi-freeze` passes with the rebuilt sysroot |
| 1.22 | `-L<dir> -lexample` with `libexample.so`, the CMake platform's `SHARED` library: "Cannot find LLVM bitcode archive libexample.a" | `ad1d8fb` | `DriverTests.LibrariesAreFoundAsArchivesUnderEitherName`, `tests/link-inputs.sh` (also a native `libexample.so` in an earlier directory) |
| 1.23 | `cmake/llvmnet.cmake` on a Windows checkout chose the POSIX `bin/llvmnet`; C++ without `--driver-mode=g++` | `0b9feb5` | `tests/cmake-toolchain.sh`; configure and build on fluorite |
| 1.24 | The `SHARED` rule took `relro` of `-z relro` for an object (`relro: No such file or directory`) and `-l:libfoo.a` as `lib:libfoo.a.a` | `2ec6639` | `tests/cmake-toolchain.sh` |
| 1.25 | `meson/llvmnet.ini`: a release build compiled C with `['-O3', '-O1']`, and C++ in C mode | `a420ead` | `tests/cmake-toolchain.sh` (where meson is installed) |
| 1.26, parts 1, 2, 4 | On Windows: `-D MSG="a\nb"` lost its backslashes, `-object-file-name=C:\...` was not a path, one side of `-ffile-prefix-map=` converted; a bare tool name matched the tool directory | `1894c72` | `ToolchainTests.ProgramArgumentsConvertOnlyPaths`, `ToolchainTests.BareToolNamesAreNotInTheCurrentDirectory` |
| 1.27 | On mainmac a kernel with a `short`, a `signed char` and an `unsigned short` after eight `int`s returned 6000065532989836 instead of 759999969836; under `DOTNET_JITMinOpts=1` an optional kernel without its library ended the process (exit 127) | `881fdea`, `f52f8e5`, docs `8507db3` | `tests/native-kernels.sh` (MinOpts run of the optional-kernel program) and `tests/jit-validation.sh`, which compiles the NativeAOT import's method uncalled; the macOS ARM64 case was checked on mainmac (759999969836 under the JIT, MinOpts and `TC_CallCountingDelayMs=0`) |
| 1.29 | Compiles and `--list-extensions` took a staged `ext/hello.old` for an installed extension ("installed as hello.old"); the assembly was loaded to read its metadata; a failed move lost the installed version | `4494315` | `tests/ext-install.sh` (fails on the old code at the staged directory); in-place reinstall runs on Linux |
| 1.30 | A data-only manifest: "The given key was not present in the dictionary"; a null library: "Value cannot be null. (Parameter 'path2')"; `"data": [null]` accepted | `36c43f4` | `tests/native-kernels.sh` |
| 1.32 (`KernelDataSource`) | `LLVMCreateTargetData` never disposed | `8ef67b1` | by inspection (a leak per call; the writer's output is checked by `tests/native-kernels.sh`) |
| 1.33 | `-mavx2 --isa=wasm-simd128` accepted (the other order is an error); `-mavx2 --isa=x86-64-v2` gave x86-64-v2, the other order x86-64-v3 | `f6d0ffc` | `DriverTests.IsaLevelsDoNotDependOnOrder` |
| 1.34, part 1 | With the packs only in a NuGet fallback folder (`NUGET_PACKAGES` empty): "An error occurred trying to start process '.../empty/microsoft.netcore.app.crossgen2.linux-x64/10.0.15/tools/crossgen2'" | `a879ac5` | `ToolchainTests.RestoredPacksAreFoundInEveryPackagesFolder`; the same `--readytorun` then builds and runs |
| 1.35 | Only `gcc` on `PATH`, `--runtime-id linux-arm64`: "the aarch64 cross sysroot is missing ... gcc: error: unrecognized command-line option '--target=aarch64-linux-gnu'"; `CppCompilerAndLinker=nosuch-cc`: .NET's process-start error | `f756216` | `tests/aot-offline.sh` |
| 1.36 | fluorite: through a `p (x86)` junction, `llvmnet-ar.cmd` failed with "\libexec\llvm\bin\llvm-ar-22.cmd was unexpected at this time"; a precompiled package's `llvm-ranlib-22.cmd` demanded .NET (exit 9009 without it); `%USERPROFILE%\.dotnet` not searched | `225fbed` | checked on fluorite: each case passes with the new `llvmnet.cmd` (no Windows test runs in the gate) |
| 1.37, `bin/llvmnet` glob | A dotnet with an empty `shared/Microsoft.NETCore.App` "has *" | `0ea46b5` | `tests/driver.sh` (exit 150, "has no runtime") |
| 1.37, `IsNativeObject` | A Mach-O dylib or executable counted as a native object | `e4ce857` | `DriverTests.NativeObjectsAreRelocatable` |
| 1.37, `-S foo.o` | The `.ll` output held bitcode (`BC\xC0\xDE`) | `e4ce857` | `tests/link-inputs.sh` (both modes) |
| 1.37, notes and colors | `-Wl,--enable-new-dtags x.c -v` gave no note; `-fcolor-diagnostics` in a response file left the driver's own error uncolored | `e4ce857` | `tests/driver.sh` |
| 1.37, `Toolchain.Launcher` | A payload on another drive than the launcher has no relative path, and the launchers prefixed it with `"$root"/` and `%~dp0` | `15f56ea` | `ToolchainTests.LaunchersNameAPayloadOnAnotherDriveByItsPath` (its Windows branch did not run here: fluorite stopped answering SSH before this fix; the Linux branch checks the relative form) |
| 2.1 (with 1.32) | A data name `x[1]; int injected(void) { return 42; }` in a manifest, or in a `--print-kernel-data` list, was compiled into the kernel library | `8ef67b1` | `tests/native-kernels.sh` |
| 2.2 | A `--cil-reference` named `l$(Configuration)ib.dll` became `lDebugib`, one named `l;ib.dll` two references | `e678014` | `ToolchainTests.NativeAotProjectNamesAreReadLiterally`; a NativeAOT publish with both references links and runs |
| 2.3 | A manifest header `../manifest.json` (or an absolute path) passed the check that the package ships its headers | `4494315` | `tests/ext-install.sh` |
| 2.9, `Extensions.cs:126` | One extension's Linux library named as another's macOS library was a clash | `4494315` | `tests/ext-install.sh` |
| 2.9, `Driver.cs` diagnostics | `-v` notes bypassed `Diagnostics` (no colors); a `Diagnostics` per source file | `e4ce857` | `tests/driver.sh` |
| 4.13, the `@` argument | `-o @out.o`: "Could not find file"; a bare `@`: "Access to the path is denied" | `e9809e9` | `ToolchainTests.ResponseFilesExpandRecursivelyAndRejectCycles`, `tests/driver.sh` |
| 4.14 | `llvmnet -xc -E -v -` printed no "search starts here" lines, so Meson warned "No include directory found" | `10ef7d0` | `tests/driver.sh` (both modes) |
| 4.15, part 1 | `llvmnet -c -o x.o -- x.c`: Clang got `--` and then took every driver option for a file ("no such file or directory: '-emit-llvm'") | `69a9455` | `DriverTests.ArgumentsAfterDoubleDashAreInputs`, `tests/driver.sh` (an input named `-library.c`) |
| 4.15, part 3 | `-Wl,-zrelro`, `-Wl,-hlibx.so.1`, `--rpath=`, `--rpath-link=`, `--soname=` rejected as native linker options | `69a9455` | `DriverTests.LinkerAliasesAreIgnored`, `tests/driver.sh` |
| 4.15, part 4 | `-Wl,--whole-archive -lweak -Wl,--no-whole-archive a.o`: natively the archive's weak definition is kept (exit 2), llvmnet kept the object's (1); by path llvmnet already matched | `69a9455` | `DriverTests.LibrariesKeepTheirPlaceAmongInputs`, `tests/link-inputs.sh` (both orders, both modes) |
| 4.15, part 5 (Meson) | A cross build's `dependency('zlib')` found the host's zlib 1.3.2 through its `.pc` | `ed6a5a5` | `tests/cmake-toolchain.sh` (`PKG_CONFIG_PATH` still finds a prefix's `.pc`) |
| 3.13, 3.14, 3.15, 3.16, 3.18, 3.19 | Dead code: the sidecar `*.so` copy, the unreachable dry-run line, the `NUL` choice, `VectorNote`, the `Length == 2` test under `Length > 2`, the identity attribute-index map | `f8d59d6` | the unit tests and the suites that cover those paths |

## Not reproduced, or the documented behavior

- **4.13, parts 1, 3 and 4** (nested relative `@file` resolved from the current directory; backslashes inside single quotes and outside quotes): Clang 22 reads response files with its GNU tokenizer on every host and does the same.
- **4.15, part 2** (`-fmodule-file=[` and exact flags such as `-Ofast` in `FrontendOptions.Joined`): both spellings reach the frontend as given, so nothing a command line does changes; `--help` parses.
- **1.34, part 2** (every `*.dll` beside the image is a crossgen2 reference): crossgen2 accepted a native ELF named `native.dll`, another llvmnet image, a copy of the image and a second `LlvmNet.Runtime` beside it, and the program ran. `AotProject` copies into a private directory, so the glob sees only the payload.
- **1.37, `-c foo.o` in place**: `llvmnet -c foo.o` with the default output `foo.o` (a 48 KB object) gives an identical object; the link reads the input before it writes.
- **1.27, the inlining path**: Tier-0 and MinOpts callers do not inline, so the wrapper was not inlined into unoptimized code; the import was bound because the wrapper itself was compiled with MinOpts, which is what `881fdea` fixes.
- **2.9, `LLVMNET_ROOT`**: [driver.md](../user/driver.md#environment) documents it as the directory with `sysroot/`, which is what it selects; the compiler and `libexec/` come from the script's own root because the bridge must match the compiler. The tests rely on this to give a toolchain another sysroot (`extension_root`).

## Deferred, or in another session's files

- **4.15, part 5 (CMake Fortran)**: the CMake files configure C and C++; Fortran is a feature (compiler identification for `llvmnet-flang` and a test project), not a fix.
- **4.15, the rest of part 4**: archive members are extracted after every object is linked (`native/linker.cpp`), so with `a.o -lfoo b.o`, where `b.o` defines `f` weakly and `libfoo.a` strongly, the object's definition is kept (exit 1) where a native link extracts the member first (exit 2). The driver now passes libraries in their places; extracting at each archive's place is the linker's, in the native bridge's files. [driver.md](../user/driver.md#link-inputs) states the current rule.
- **1.26, part 3** (`LlvmManaged.ProgramPath`): the native bridge's file.
- **1.15** (the ABI stamp linked twice): the native bridge's; it also reaches `-S` on IR and objects.
- **1.29 on Windows**: the lock of a loaded assembly was not reproduced on Windows (fluorite stopped answering SSH); `4494315` reads the metadata without loading it, and the in-place reinstall it would block runs in `tests/ext-install.sh` on Linux.

## Tests

The unit tests (207) pass, as do `tests/run.sh driver link-inputs cmake-toolchain driver-reference ext-install aot-offline launcher-identity x86-intrinsics native-kernels system-abi abi-freeze` at the commits that touched them. The PR gate (`tests/run.sh --tag core --tag toolchain --exclude-tag slow`, in a 16 GB memory scope) passes on `684b8e3`: 123 tests, 0 failures, in 695 s. Its first run, on `18666b2`, failed `jit-validation` alone, which compiles every method uncalled and so bound the NativeAOT import of the optional-kernel fixture's absent library through the method `881fdea` added; `f52f8e5` fixes that.
