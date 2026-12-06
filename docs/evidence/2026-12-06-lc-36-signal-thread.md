# Evidence: the signal thread's own musl thread state (LC-36; 2026-12-06)

Build host: Linux x86-64 (Debian forky, kernel 7.3.6), AMD Ryzen AI MAX+ 395 (16 cores, 32 threads), .NET SDK 10.0.404 (runtime 10.0.15), LLVM/Clang 22.1.8, branch `claude/hopeful-hofstadter-732838` from master `ae09f98`.

## What was asked

[LC-36](../plan/02-portable-c-library.md) carries out the owner's decision under [ADR-07](../plan/decisions.md#adr-07-portable-threading-model), option (c), on the second half of review 1.73. In portable mode the handler of a signal sent from outside (`SIGINT`, `SIGTERM`, `SIGHUP`, `SIGQUIT`, and on Linux the other signals below 32 that the CLR does not use) ran on the .NET thread that reported it, with the main thread's musl thread descriptor: `HostProcess.DeliverExternal` set `threadPointer = processThreadPointer`. `errno`, thread-specific data and the thread id that musl records in `FILE` locks were therefore the main thread's. LC-34 had made such signals wait while the main thread blocks them and run their handlers one at a time. The handler should instead get a descriptor and thread-local blocks of its own through `__llvmnet_attach_thread`, made at the first signal from outside, and run as on another thread of a native program.

## Which threads .NET runs the handlers on, and the design

`PosixSignalRegistration.Unix.cs` (`OnPosixSignal`, .NET 10, `artifacts/coreclr/runtime` at `7f4a969`) runs on the native signal-handling thread and moves each signal elsewhere: `SIGINT`, `SIGQUIT` and `SIGTERM` to a new background thread named ".NET Signal Handler", one per signal, and every other signal to the thread pool. So there is no fixed thread. Attaching each .NET thread that reports a signal would make a descriptor per `SIGTERM` that only a finalizer could release.

The handlers therefore share one descriptor and thread id, the program's signal thread. Each delivery borrows them on the reporting .NET thread, under the lock that LC-34 added to run these handlers one at a time, and gives back the thread's own afterwards. The descriptor lasts as long as the process.

Two other designs were measured and rejected with libc-test's `functional/popen`. That test installs a `SIGUSR1` handler, writes to a `popen` child that runs `kill -USR1 $PPID` and exits, and checks after `pclose` that the handler ran. Natively the kernel delivers the signal before `waitpid` returns. In portable mode it is a race between .NET's thread-pool item for `SIGUSR1` and the main thread waking from the child's exit. The comparison program below is `race.c`: the same pattern 30 times in one process, reporting the first signal and the rest. The 50-run figures alternate master's runtime and this branch's on the same image.

| Design | `functional/popen` alone | `race.c` (first; later) |
| --- | --- | --- |
| master `ae09f98` (borrows the main thread's descriptor) | 18 of 20; 46 of 50 | 3 of 3; 87 of 87 |
| a dedicated runtime thread started at the first signal, which .NET's threads wake | 1 of 20 | 2 of 3; 78 of 87 |
| borrowed descriptor made at the first signal | 1 of 20 | 3 of 3; 87 of 87 |
| borrowed descriptor made when the handler is installed (this branch) | 17 of 20; 49 of 50 | 3 of 3; 87 of 87 |

The dedicated thread was the first version. It was the cleanest model (one thread, one stack, one set of `_Thread_local` variables), but it added a thread start at the first signal and a wake-up at each signal. Making the descriptor at the first signal took 1.5 to 2.2 ms under the JIT (timed around the call to `__llvmnet_attach_thread` in three runs, mostly compiling the musl code). In both cases `pclose` usually returned first, and the late handler then found `SIGUSR1` reset to the default and ended the test ("Terminated by signal 10"). So the runtime makes the descriptor on a thread-pool thread when the program first installs a handler for a signal that can come from outside, rather than at the first signal as ADR-07's estimate said. The cost is the same: one descriptor, made once per process. It is paid by a program that installs such a handler, whether or not a signal comes.

## Change

- `src/LlvmNet.Runtime/Host/HostProcess.cs`: `DeliverExternal` keeps LC-34's protocol (the pending bit, the main thread's mask, the default action left to .NET) and now returns early for an ignored signal. Under `externalGate` it makes the descriptor if the background work has not yet done so (`MakeSignalThread`). It then swaps the thread's `threadPointer` and `threadId` for the signal thread's around `Deliver`, so a thread-pool thread keeps no program state afterwards. `UpdateRegistration` queues `MakeSignalThread` on the thread pool once, when it registers the first real handler. An image without the attachment lends the main thread's descriptor, as before.
- `src/LlvmNet.Runtime/HostLibraries.cs`: `NativeCallbacks.AttachThread` calls the registered `__llvmnet_attach_thread`.
- `ports/musl/src/thread/llvmnet/__llvmnet_attach_thread.c`: the NX-08 start-up constructor became `__llvmnet_prepare_threads`, which turns on locking as the first `pthread_create` does and counts the attached threads as one more thread, once, on a program thread. `__tl_lock` and `__tl_unlock` are weak there, as in musl's other users, so linking the attachment does not pull in `pthread_create`.
- `ports/musl/src/thread/llvmnet/__llvmnet_host_threads.c` (new) is the constructor that calls `__llvmnet_prepare_threads` at start. As before, the driver links it into images with a native extension or an embedded C library (`Driver.cs`, required symbols).
- `ports/musl/src/signal/llvmnet/sigaction.c` (new; upstream plus one call): installing a handler for a signal that can come from outside (below 32, not a fault, not `SIGCHLD`) calls `__llvmnet_prepare_threads` before the `rt_sigaction` system call. Locking is therefore on before the descriptor is made or a handler can run, and it is turned on while the program has only its main thread, so no stream is in use elsewhere. The call also links the attachment into the image. A program that only ignores or resets signals links it without turning on locking, and one that never calls `sigaction` or `signal` does not link it.
- `Driver.cs` keeps `__llvmnet_attach_thread` and `__llvmnet_detach_thread` external in every portable executable, so an image that links them through `sigaction` keeps them, and `CilCompiler` registers them (`NativeCallbacks.RegisterThreads`) as it does for extension images.

What it costs: one descriptor (one page: TLS and the TSD area) and one thread-pool work item, once the program installs a handler for a signal that can come from outside. From then on stdio locking is on, as in a program that has created a thread. In such a handler, `pthread_self()` and `gettid()` name a thread the program did not create, the same one every time. Its `_Thread_local` variables are those of the reporting .NET thread, as before LC-36: separate from the main thread's but not kept from one signal to the next.

| Image | `__llvmnet_attach_thread` | `__llvmnet_host_threads` | `pthread_create` |
| --- | --- | --- | --- |
| `printf` only | not linked | not linked | not linked |
| `signal(SIGTERM, handler)` | linked | not linked | not linked |
| `signal(SIGPIPE, SIG_IGN)` | linked (locking stays off) | not linked | not linked |
| `tests/ext-gen.sh` extension image (JIT) | linked | linked | |

## Test

`tests/host-threads.sh` gains the check `external-thread-state` (`tests/c/host-threads.c`, now 20 checks against native). It installs one handler for `SIGTERM`, `SIGHUP` and `SIGUSR1`. In each of four rounds the handler:

1. takes `stdout`'s lock with `flockfile` and prints a line;
2. writes `errno`, a pthread key and a `_Thread_local` variable;
3. sleeps 300 ms, reads the three back, and prints a second line.

Once the handler has started, the main thread writes the same three and prints a line of its own. Each side then reports whether it kept what it wrote, and the order of the lines shows whether the handler's lock kept the main thread out. Natively the handler interrupts the main thread and returns before the main thread goes on; on its own thread, the main thread's `printf` waits for the lock. Either way the output is the same.

`tests/host-threads.sh` sends the first signal (`SIGTERM`). The program sends the others with `kill(1)` through `posix_spawnp`: `SIGHUP`, `SIGUSR1` and `SIGTERM` again, so they reach both a new .NET thread and the thread pool. The program does not create a thread itself, so before the fix musl's locking was off.

The check leaves out `SIGINT`. The script starts the program as a background job, which starts with `SIGINT` ignored. .NET then never reports `SIGINT` (see the follow-ups), while the native program's `sigaction` overrides the ignored disposition.

With master's compiler, runtime and sysroot the check differs from native in every round. The main thread's line lands between the handler's two lines, and both sides lose `errno` and the key:

```
ready
handler for SIGTERM begins
main thread writes in round 1
handler for SIGTERM ends
round 1: handler finished errno, key and _Thread_local lost, lost, kept; main thread lost, lost, kept
...
every handler ran on the same thread: yes
```

Native, and this branch under the JIT and as NativeAOT:

```
ready
handler for SIGTERM begins
handler for SIGTERM ends
main thread writes in round 1
round 1: handler finished errno, key and _Thread_local kept, kept, kept; main thread kept, kept, kept
...
every handler ran on the same thread: yes
exit 0
```

`_Thread_local` was already separate before the fix, because llvmnet keeps it in `[ThreadStatic]` fields, per .NET thread. A scratch copy of the check that reports on stderr whether the main thread wrote while the handler slept did so in all four rounds on this branch. So the fixed build passes because the main thread waits for the handler's lock and has state of its own, not because the handler had already returned.

## Test runs

All on `b5b2051`, each inside a 16 GB memory scope while no other gate ran:

- `external-thread-state` alone: 5 of 5 runs equal to native under the JIT and 5 of 5 as NativeAOT (`--nativeaot`), besides the gate's run.
- The PR gate, `tests/run.sh --tag core --tag toolchain --exclude-tag slow`: 125 passed, 0 failed, in 655 s. Among them are `host-threads` (20 of 20 checks equal to native), `ext-gen` (NX-08's host threads, whose locking now comes from `__llvmnet_host_threads`), `embedded-libc`, `limitations` and `host`.
- `tests/run.sh libc-conformance` (142 s): functional 59 of 67, regression 59 of 67, math 192 of 195, api 74 of 74, as in the last run ([LC-35](2026-12-06-review-host-files.md)). The failures are the same 19 tests, and `functional/popen` passes. The dedicated-thread version also passed the gate (125 of 125), but its libc-test run had functional 58 of 67, with `popen` failing as above.
- Scratch programs equal to native under the JIT: a handler that calls `exit(7)`; `SA_RESETHAND`, where a second `SIGTERM` ends the program with status 143; and 50 `SIGUSR1` sent at once.

## Follow-ups and limits

- **Signals ignored at start.** .NET does not handle a signal whose disposition was `SIG_IGN` when the process started (`InstallSignalHandler` in `src/native/libs/System.Native/pal_signal.c`). A portable program started with `SIGINT` and `SIGQUIT` ignored (a background job of a non-interactive shell) or with `SIGHUP` ignored (`nohup`) never runs a handler it installs for them, while natively `sigaction` replaces the inherited disposition. This predates LC-36 and is not in `docs/dev/host-abi.md`; it needs its own item.
- `pthread_exit` in such a handler ends the process with status 0. musl sees the attached descriptor as the only one on its thread list, as for NX-08's host threads ("`pthread_join` and `pthread_exit` do not apply"). This follows from reading musl's `__pthread_exit`; it was not run.
- LC-34's window remains: a handler that a .NET thread has taken can still be running when the main thread blocks that signal.
- C++ `thread_local` destructors that a handler registers do not run, as before: the reporting .NET thread ends, or goes back to the pool, without running them.
- Windows and macOS were not run. The change is in host-independent code (`HostProcess`, the musl port, the driver), and only the .NET thread that reports a signal differs there: macOS uses the same `OnPosixSignal`, and on Windows .NET calls the handlers from its console control handler (`PosixSignalRegistration.Windows.cs`).
