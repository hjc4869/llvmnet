# Evidence: signals the process starts with ignored (LC-37; 2026-12-06)

Build host: Linux x86-64 (Debian forky, kernel 7.3.6), AMD Ryzen AI MAX+ 395 (16 cores, 32 threads), .NET SDK 10.0.404 (runtime 10.0.15), LLVM/Clang 22.1.8, branch `claude/zealous-kirch-d1064d` from master `c0f0c06` (LC-36 merged). macOS: mainmac (macOS 27.2.1, ARM64, .NET runtime 10.0.14). Windows: fluorite (x64, .NET runtime 10.0.15).

## What was asked

LC-36 found that its test could not send `SIGINT` ([evidence](2026-12-06-lc-36-signal-thread.md#follow-ups-and-limits)). A background job of a non-interactive shell starts with `SIGINT` and `SIGQUIT` ignored, and `nohup` starts its command with `SIGHUP` ignored. Natively, `sigaction` replaces the inherited `SIG_IGN`, so a handler the program installs runs. In portable mode it never ran. [LC-37](../plan/02-portable-c-library.md) is to fix that, or document it where .NET makes a fix impossible without native code the portable runtime may not use. A signal the program ignores itself, and one it never touches, must stay ignored.

## Reproduction

`ign.c` installs one handler for `SIGHUP`, `SIGINT` and `SIGQUIT`, prints what `sigaction` reported as the old action, and waits. A script starts it as a background job, with `env --ignore-signal=HUP` or without, and sends the three signals with `kill`.

| Build | Started as | Old actions reported (HUP, INT, QUIT) | Handlers that ran |
| --- | --- | --- | --- |
| native (Clang) | background job | default, ignored, ignored | all three |
| native (Clang) | background job, `HUP` ignored | ignored, ignored, ignored | all three |
| portable, master's runtime, JIT and NativeAOT | background job | default, default, default | `SIGHUP` only |
| portable, master's runtime, JIT and NativeAOT | background job, `HUP` ignored | default, default, default | none |
| portable, this branch, JIT and NativeAOT | either | as native | all three |

macOS, under the JIT, gives the same rows with master's runtime and this branch's (the native build compiled there with Apple Clang; signals ignored with `trap '' …; exec`). `nohup` itself, with a program that installs a `SIGHUP` handler, gives "was ignored" and "handler ran" natively, under the JIT and as NativeAOT on this branch.

Master's runtime also reported the inherited signals as `SIG_DFL`. A program using the usual idiom `if (signal(SIGQUIT, SIG_IGN) != SIG_IGN) signal(SIGQUIT, handler);` therefore installed the handler that a native build leaves out, and `raise(SIGQUIT)` ran it.

## Why .NET leaves them alone

`PosixSignalRegistration` calls `SystemNative_EnablePosixSignalHandling`, which installs .NET's handler through `InstallSignalHandler` (`src/native/libs/System.Native/pal_signal.c`, `artifacts/coreclr/runtime` at `7f4a969`). That function reads the current disposition first, and when it is `SIG_IGN` it marks the signal installed and returns success without installing anything ("We respect ignored signals"), so that children keep the signal ignored across `exec`. The registration therefore succeeds and is never called.

For `SIGHUP` and the other signals, disposing of the registration restores the disposition .NET read and clears the mark, so .NET looks again at the next registration. `SIGINT`, `SIGQUIT` and `SIGCONT` are different: `InitializeSignalHandlingCore` installs them once, when .NET first sets up the terminal, at the first signal registration, `Console` use or `Process` start (on Linux and macOS, `HAS_CONSOLE_SIGNALS`). `SystemNative_DisablePosixSignalHandling` never restores them. If `SIGINT` was ignored at that moment, .NET never installs a handler for it, whatever the disposition becomes later.

.NET has no public API that sets a disposition. Resetting the host's `SIGINT` to `SIG_DFL` before registering therefore cannot work once .NET has looked at it: the signal would then end the process.

## Change

`src/LlvmNet.Runtime/Host/HostProcess.cs`:

- `HostSignalActions` reads and sets the host's dispositions through the C library's `sigaction` on Linux, macOS and FreeBSD. The function comes from `NativeLibrary.GetMainProgramHandle()` (`dlopen(NULL)`), as the runtime already finds native extensions' symbols, under the JIT and as NativeAOT. Only the handler is read or set: it is the first field of `struct sigaction` on all three, and the structure is at most 152 bytes, so a 256-byte buffer holds it. On Windows the class is unavailable, and nothing below runs.
- `InheritDispositions` runs once, before the program first reads or sets a signal action, blocks a signal on the main thread, or raises one. Every signal that can come from outside and is `SIG_IGN` on the host is reported to the program as `SIG_IGN` and recorded. `SIGPIPE` is left out, because the CLR ignores it itself.
- `UpdateRegistration`, for such a signal:
  - with `SIG_IGN`, sets `SIG_IGN` on the host, so children inherit it ignored as natively;
  - with `SIG_DFL` and no registration (the main thread does not block it), sets `SIG_DFL` on the host, so the signal ends the process as natively;
  - with a handler, registers as before. If .NET left the signal ignored (or at the default, after an earlier `SIG_DFL`), the signal gets the action .NET installed for `SIGCONT` (signal 18 on Linux, 19 on macOS and FreeBSD) when it set up the terminal. That action is .NET's `SignalHandler`, which writes any signal's number to .NET's pipe; .NET's signal thread then calls the registrations of that signal, which `EnablePosixSignalHandling` marked present. The copy replaces `SIG_IGN` directly, so no signal can end the process in between. Without a handler on `SIGCONT` (`SIGCONT` itself ignored at start) the signal stays ignored, as before.
- `DeliverExternal`: .NET still takes such a signal's original action to be `SIG_IGN`, so when a lent signal arrives with `SIG_DFL` (after `SA_RESETHAND`, or while the main thread blocked it) and nothing cancels it, .NET would ignore it. The runtime takes the default action itself, as for a signal raised in the process: `Terminated by signal N` and exit status 128 + N.

A program that installs nothing for a signal it started with ignored keeps the host's `SIG_IGN` untouched, so it is discarded and children inherit it, as before. Signals the process did not start with ignored take the same path as before; the only cost is reading the dispositions once (about 22 `sigaction` calls on Linux, 4 on macOS) when the program first uses a signal call.

This is the first call from the portable host layer into the host's C library. It is used only where .NET has no API, degrades to the earlier behavior where the symbol is missing, and does not reach Windows. Documenting the limitation instead would have left `nohup` and background jobs broken for every portable program that handles `SIGHUP` or `SIGINT`.

## Test

`tests/host-threads.sh` gains two checks of `tests/c/host-threads.c`, started under `timeout` with `bash -c 'trap "" HUP INT QUIT; exec "$@"'`, as a background job or `nohup` would start them:

- `ignored-at-start` prints the three inherited actions and keeps `SIGQUIT` ignored with the idiom above. It installs a handler for `SIGHUP` and `SIGINT` with `SA_RESTART` and sends the three signals through `kill(1)`. Then it raises `SIGQUIT`, ignores `SIGINT` again, starts a child shell that reports which of the three it starts with ignored (from `SigIgn` in `/proc/self/status`), and sends `SIGINT`, which must be discarded. It installs the handler again and sends `SIGINT`, sets `SA_RESETHAND` on `SIGHUP` and sends it twice: the handler runs once, and the second signal ends the process with status 129.
- `ignored-at-start-default` sets `SIGINT` to `SIG_DFL` and sends it, which ends the process with status 130.

Native, and this branch under the JIT and as NativeAOT:

```
SIGHUP starts ignored
SIGINT starts ignored
SIGQUIT starts ignored
SIGHUP from outside: handler ran 1 times
SIGINT from outside: handler ran 1 times
SIGQUIT from outside: handler ran 0 times
raise(SIGQUIT): handler ran 0 times
SIGINT ignored again; a child starts with these ignored: SIGINT SIGQUIT
SIGINT from outside: handler ran 1 times
SIGINT handled again; from outside: handler ran 2 times
SIGHUP with SA_RESETHAND from outside: handler ran 2 times; the next one ends the process
exit 129
```

With master's runtime (the same image, master's `LlvmNet.Runtime.dll`), every line about the inherited signals differs. All three start "not ignored", and no handler runs from outside. `raise(SIGQUIT)` runs the handler the idiom installed. The child starts with all three ignored. The last `SIGHUP` does not end the process (`still running`, exit 0), and `ignored-at-start-default` keeps running where native ends with 130.

`external-thread-state` (LC-36) still leaves `SIGINT` out; its comment now points to these checks.

## Test runs

On `072cc80`, each inside a 16 GB memory scope while no other gate ran:

- The two new checks: 5 of 5 runs equal to native under the JIT and 5 of 5 as NativeAOT (20 of 20 check runs), besides the gate's run.
- `tests/run.sh host-threads limitations`: `host-threads` 22 of 22 checks equal to native; `limitations` passes with the regenerated page.
- The PR gate, `tests/run.sh --tag core --tag toolchain --exclude-tag slow`: 125 passed, 0 failed, in 611 s. Among them are `host-threads` (22 of 22 checks equal to native), `host`, `ext-gen`, `embedded-libc` and `limitations`.
- Scratch programs, compared with native on Linux:
  - `SIGUSR1`, `SIGUSR2` and `SIGALRM` ignored at start, then a handler: equal under the JIT.
  - `SIG_DFL` on an inherited `SIGINT` while the main thread blocks it: pending, and unblocking it ends the process (130).
  - `SA_RESETHAND` on an inherited `SIGINT`: the second `SIGINT` ends the process (130).
  - A program that installs nothing, started with `SIGTERM` or `SIGHUP` ignored: still running after the signal.
- macOS (mainmac), with the image built on Linux, against Apple Clang's native build: `ign.c` with nothing extra ignored and with `HUP`, `INT` and `QUIT` ignored; `SIG_DFL`, and `SA_RESETHAND` with two `SIGINT`s. All equal to native with this branch's runtime; the first two differ with master's, as on Linux. The lent action there comes from `SIGCONT`, signal 19.
- Windows (fluorite): a program that installs handlers for the four signals, raises them, ignores `SIGINT` and ends with `SIGTERM` prints the same with master's runtime and this branch's (exit 143). The new code does not run there.

## Follow-ups and limits

- Under the JIT, CoreCLR's PAL installs a `SIGTERM` handler at start even over `SIG_IGN` (`handle_signal(SIGTERM, …)` without `skipIgnored` in `src/coreclr/pal/src/exception/signal.cpp`). That handler restores the old action and re-sends the signal. So the signal stays ignored and a handler the program installs runs, but the program sees `SIGTERM` with the default action. As NativeAOT it sees `SIG_IGN`, as natively. This is in `docs/user/limitations.md`.
- A signal ignored at start that the program then ignores itself is ignored on the host again, so children inherit it. A signal the process did not start with ignored and that the program ignores is still a registration that cancels it, as before, so children start with the default action where natively they inherit `SIG_IGN`. This predates LC-37.
- Natively, a blocked signal whose action is `SIG_IGN` is still queued, and `sigpending` reports it. In portable mode an inherited `SIG_IGN` stays on the host, so the kernel discards it.
- Replacing one handler of an inherited `SIGHUP` with another disposes of .NET's registration first, which puts `SIG_IGN` back until the new one is made. A signal in that window is lost, where natively it runs a handler. For signals not ignored at start, the same window is the default action, as before.
- With `SIGCONT` ignored at start, there is no .NET action to lend, and a signal ignored at start stays ignored even with a handler.
- The runtime relies on two details of `pal_signal.c` that .NET does not document: `SignalHandler` handles any signal by its number, and `EnablePosixSignalHandling` marks a registration present even when it installs nothing. `ignored-at-start` fails if either changes.
