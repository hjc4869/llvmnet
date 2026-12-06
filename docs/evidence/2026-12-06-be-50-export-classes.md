# Evidence: libraries with more exports than one class holds (BE-50; 2026-12-06)

Build host: Linux x86-64 (Debian forky), 32 threads, .NET SDK 10.0.404, Clang 22.1.8. Branch `claude/amazing-chaplygin-8d1d53` from master `ae09f98`; the change is `97ad023`.

## What was asked

A managed library (`-shared`, `--emit-library`) exports each C function as a public static method of the class `Program`, and one class holds at most 65,535 methods. BE-49 (review 1.54) gave exports and the 8 entry methods `Program`'s room first and made more exports than that a compile-time error. The owner decided to lift the limit under ADR-09: a library whose exports fit `Program` keeps every export there, unchanged; a larger one places the rest in further public classes by a rule that keeps each export's class from one build to the next, so that adding one export moves no other; and the generated C header and the documentation name each export's class.

## The rule

- **Under the limit.** A library whose exports fit `Program` keeps all of them there. The limit is BE-49's count: 8 entry methods plus one per exported function and one per exported alias, at most 65,535, so at most 65,527 exports. Nothing changes for these libraries: their images are byte-identical to master's (below).
- **Over the limit.** Each export method goes to the class given by the first byte of the SHA-256 of its name's UTF-8 bytes. Byte 0 is `Program`. Any other byte is the public class `Program01` to `ProgramFF`, the byte in two upper-case hexadecimal digits. Only classes that hold an export are defined.
- **Export methods.** An exported function's method is named by the function. An exported alias of a static or hidden function has a wrapper method named by the alias. An exported alias of an exported function adds its C name to the function's method, so it is in the function's class.
- **Form.** An export on `Program` keeps its form: the function itself, or a wrapper where the library embeds the C library or the function returns a small vector. An export in a further class is a public wrapper, and the function stays internal. The library's own code calls the function directly and never enters the further classes.
- **Initialization.** Each further class has a type initializer that reads a field of `Program` (`__llvmnet_exports`, defined only in such libraries), so `Program`'s type initializer, which sets up the globals and runs the static constructors, runs before any export of the class does.
- **Limit.** A further class holds 65,534 exports beside its type initializer, and `Program` holds 65,527 beside its entry methods. The compile-time error stays only for a class that more names hash to. A natural library reaches that at about 16.8 million exports, twice what an assembly's 16,777,215 method rows allow, since each such export is two methods. Short of that, only names chosen to collide do. The message names the class and the count.

Each export's class is a function of its name alone. While a library stays over the limit, adding, removing or renaming other exports moves none of it, and every rebuild places it the same way.

### Which exports stay on `Program`

Some exports must move when a library first crosses the limit, whatever the rule. At 65,528 exports, a rule that depends only on the set of names would have to keep, for every one of the 65,528 names, the other 65,527 on `Program`. That would put every name both on `Program` and off it.

So the choice is how many move, against where a limit returns:

- **Any fixed share kept by name has its own limit.** A rule that keeps a share *s* of the exports on `Program` by name fills `Program` at about 65,527 / *s* exports. Past that, it needs the error again, or a second rule that moves exports a second time.
- **The smallest share has no reachable limit.** With 1/256, `Program` fills only where the other classes do, beyond what an assembly holds. That is the share the hash gives `Program` by making it class 0 of 256.

The crossing therefore moves about 255 of every 256 exports out of `Program`, once.

| Rule considered | Stable over the limit | Program's share | Where it fails | Verdict |
|---|---|---|---|---|
| SHA-256 first byte, `Program` is class 0 of 256 (chosen) | yes | 1/256 | names chosen to collide | implemented |
| Same hash, `Program` keeps no export once over the limit | yes | none | as above | Clearer statement, but `Program` loses even its 1/256, and the classes would number 256 beside `Program` |
| `Program` keeps the half of names whose hash is below 128 | yes | 1/2 | `Program` fills at about 131,000 exports | Brings back a limit that libraries such as libLLVM reach |
| Unmangled C names stay on `Program`, C++ `_Z` names hash | no | the C names | second rule needed once the C names alone exceed 65,527, and adding one then moves 65,527 | Kind to C APIs of C++ libraries, but breaks "adding one export moves no other" |
| Definition order: fill `Program`, then `Program2`, ... | no | first 65,527 | inserting a function earlier moves later ones | rejected |
| Sorted names in chunks | no | first names | a new name moves every later one | rejected |
| FNV-1a or CRC-32 in place of SHA-256 | yes | 1/256 | FNV-1a's low byte depends only on the low bytes of each step (multiplier 0x01000193), CRC-32 has variants | SHA-256 is one standard, available in every language and as `sha256sum`, and costs about a microsecond per name |
| Classes nested in `Program` (`Program.X3F`) | yes | 1/256 | none | top-level classes are simpler for reflection, ILC and C# callers |

Within the owner's decision, the rule's parameters (the hash, 256 classes, the names, `Program` as class 0) are a public surface that cannot change once released without moving exports. They are proposed to the owner under [ADR-09](../plan/decisions.md#adr-09-portable-abi-evolution), with this rule implemented as the default.

## Implementation

`src/LlvmNet.Compiler/CilCompiler.cs`:

- **`ProgramMethods`** counts the exports as before. Under the limit it returns the same count, so internal methods fill `Program` as BE-49 placed them.
- **Over the limit**, it hashes each export method's name and checks every class's room. It defines the field `Program.__llvmnet_exports` and, in index order, the further classes that hold an export, each with its type initializer. It returns the entry methods plus class 0's exports, so internal methods take the rest of `Program`'s room as before.
- **`ExportClassIndex`** and **`ExportClassName`** are the rule. **`ExportClass`** gives `Program` for any library under the limit.
- **Definition loop.** An export whose class is not `Program` is wrapped (`ExportWrapper`, which now takes the class), like the exports of `--embed-libc` libraries; an alias wrapper goes to the alias's class.

`--cil-reference` already resolved exports in every exported type (`Assembly.GetExportedTypes`), so consumers needed no change. `tests/LlvmNet.Checks` gained `export-classes <library>`, which prints each C name and its method's class, and `inspect` prints how many exports each further class holds.

## Tests

- **`tests/many-functions.sh`.** The existing library (70,000 functions, 35,001 exports) must list every export on `Program`, in both runtime modes.
- **The new library.** `tests/c/many-functions.py --exports 66000` writes 66,000 exported functions, an alias of an exported function, an alias of a static function, and `first_call`. `first_call` is an export outside `Program` whose only global is past `Program`'s 32,768 address fields, in `__Statics1`, a class without a type initializer.
- **What the test checks, in both modes.** The listing must equal the classes the generator computes with Python's `hashlib`, an implementation of the rule independent of the compiler's. The consumer must print what the native build prints. It calls `first_call` first, then three exports on `Program`, three in other classes, and the two aliases.
- **One more export.** A rebuild with `added_export` must list every other export in the class of the first build.
- **The trigger.** With the further classes' type initializers emptied (the field read removed), the consumer fails with `System.NullReferenceException` in `LlvmNet.Methods2.Program.first_call()`, called from `ProgramD9.first_call()`. With them, it prints `first_call 4242`.
- **`tests/LlvmNet.UnitTests/ExportClassesTests.cs`** pins six names to their classes, so a change of the rule fails a unit test too: `f61` → `Program`, `f0` → `Program86`, `main` → `Program0D`, `LLVMBuildAdd` → `ProgramE9`, `_ZN4llvm11LLVMContextC1Ev` → `Program9C`, `naïve` → `ProgramF8`.

The 66,004 exports of the library over the limit fill all 255 further classes with 210 to 299 exports each, and 246 stay on `Program`. The binomial spread for 65,528 exports is 256 ± 16 per class. The portable library compiles in 20.5 s, has 132,018 method bodies, and is 15.1 MB.

A NativeAOT consumer of the portable library (`--nativeaot consumer.c --cil-reference Spread.dll`) builds in 26 s and prints what the native build prints, `first_call 4242` first, so ILC keeps the further classes' type initializers.

`many-functions` passes alone in 172 s, against 85 s in recent gates before this change.

The PR gate (`tests/run.sh --tag core --tag toolchain --exclude-tag slow`) passed on `97ad023` without its last test edit, the cleanup below: 125 passed, 0 failed, 0 timed out in 737 s. `many-functions` took 183 s and `jit-validation` 240 s; the latter compiles every image the tests leave, the new libraries included. The rebuild with one more export repeats one of them, and JIT-compiling it took 14 s, so the test now deletes it once compared; `many-functions` then passed alone again in 199 s.

## Libraries under the limit are unchanged

Master's compiler (`ae09f98`) and the branch's translated the same linked bitcode (`--keep-ir`, then `-x ir`). The images are byte-identical:

| Input | Mode | Size |
|---|---|---|
| `tests/c/many-functions.py --library 70000` (35,001 exports, BE-49's case) | portable | 10,624,512 |
| the same | system | 14,673,920 |
| `tests/c/linkage/library.c` (aliases, `-O1`) | portable, system | 3,072 |
| `tests/c/visibility.c` | portable, system | 3,072 |
| `tests/cpp/embedded-libc.cpp` (`--embed-libc`, wrapped exports) | portable | 641,024 |
| `tests/c/many-functions.py 70000` (a program) | portable | 9,888,256 |

## What is not done

- **The C header.** The generated C header does not exist yet: TC-09, which adds it, is open. The decision's requirement that the header name each export's class is recorded in TC-09. Until then, `LlvmNet.Checks export-classes` lists the classes, and the managed-library documentation (`docs/user/linking.md`) gives the rule.
- **Function addresses.** In portable mode, a function's address taken in a consumer differs from its address taken in the library when its export is a wrapper. That was already true of `--embed-libc` libraries and small vector results, and now also holds for exports in further classes. An experiment comparing `&f` across the boundary printed 1 natively, 0 for an export in `Program45` and 1 for one on `Program`. In system mode it printed 0 for both, as each image has its own native entry points. The documentation says so.
