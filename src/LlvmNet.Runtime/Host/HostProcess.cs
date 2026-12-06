using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static LlvmNet.Runtime.Linux;

namespace LlvmNet.Runtime;

/// <summary>
/// Process services: exit, signals, child processes, identity and limits. Signals raised inside the process are
/// delivered synchronously on the raising thread, honoring masks. Signals from outside honor the main thread's mask:
/// one it blocks stays pending for the process, and the main thread runs its handler when it unblocks it; others reach
/// installed handlers on a .NET signal thread, one handler at a time, with the musl thread state of the program's signal
/// thread. A signal from outside that the process started with ignored is reported so and stays ignored until the
/// program installs a handler or SIG_DFL. posix_spawn, system and popen start host processes through __llvmnet_spawn.
/// </summary>
public static unsafe partial class HostSyscalls
{
    private static readonly object signalGate = new();
    private static readonly SignalAction[] signalActions = new SignalAction[NSIG + 1];
    private static readonly Dictionary<int, PosixSignalRegistration> signalRegistrations = [];
    [ThreadStatic] private static ulong blockedSignals;
    [ThreadStatic] private static ulong pendingSignals;
    /// <summary>Whether this is the main thread: the first to set a thread pointer.</summary>
    [ThreadStatic] private static bool mainThread;
    /// <summary>The main thread's signal mask, which signals from outside honor.</summary>
    private static ulong mainBlockedSignals;
    /// <summary>Signals from outside that arrived while the main thread blocked them.</summary>
    private static ulong processPendingSignals;
    /// <summary>
    /// Handlers of signals from outside run one at a time, on the .NET thread that reports the signal: a new thread each
    /// time for SIGINT, SIGQUIT and SIGTERM, a thread-pool thread for the others. They run as the program's signal
    /// thread (LC-36): each delivery borrows one musl descriptor and thread id, which the musl port makes
    /// (<see cref="NativeCallbacks.AttachThread"/>), so a handler has an errno and thread-specific data of its own, and
    /// the stdio locks it takes exclude the main thread, as on another thread of a native program. Running the handler
    /// on the reporting thread, rather than handing it to a thread of the runtime's own, keeps it as prompt as .NET
    /// reports it, and the descriptor is made in the background once the program installs a handler, because making it
    /// costs about 2 ms under the JIT: either delay let the parent's pclose return before a child's kill reached its
    /// handler, which natively runs first (libc-test's functional/popen).
    /// </summary>
    private static readonly object externalGate = new();
    private static nint signalThreadPointer;
    private static int signalThreadId;
    private static int signalThreadRequested;
    /// <summary>
    /// The signals from outside that every host can deliver. Blocking one on the main thread registers for it even with the
    /// default action, so it stays pending instead of ending the process at once.
    /// </summary>
    private const ulong HostSignals = 1UL << (SIGHUP - 1) | 1UL << (SIGINT - 1) | 1UL << (SIGQUIT - 1) | 1UL << (SIGTERM - 1);
    /// <summary>
    /// Signals from outside that the process started with ignored (LC-37), such as SIGINT and SIGQUIT in a background job
    /// and SIGHUP under nohup: the program sees them ignored, as natively, and a handler it installs must replace that.
    /// .NET does not: a registration for a signal that was SIG_IGN when .NET looked at it succeeds without installing a
    /// handler (InstallSignalHandler in pal_signal.c), and .NET looks at SIGINT and SIGQUIT only once, when it sets up the
    /// terminal at its first signal registration, console or process use. Set once, by <see cref="InheritDispositions"/>.
    /// </summary>
    private static ulong inheritedIgnored;
    /// <summary>
    /// Of those, the signals that have .NET's handler for SIGCONT lent to them, under <see cref="signalGate"/>. That handler
    /// reports any signal to its registrations, but .NET still takes the signal's original action to be SIG_IGN, so its
    /// default action for one that no registration cancels is to ignore it.
    /// </summary>
    private static ulong lentSignals;
    private static bool dispositionsInherited;

    private static ulong Bit(int signal) => 1UL << (signal - 1);

    /// <summary>
    /// The host's own signal dispositions on Linux, macOS and FreeBSD, through the C library's sigaction, which .NET
    /// exposes no API for. Only the handler, first in struct sigaction on all three, is read or set; a lent action is
    /// copied whole. Unavailable on Windows, where a signal from outside has no disposition to inherit.
    /// </summary>
    private static class HostSignalActions
    {
        /// <summary>At least struct sigaction: 152 bytes on Linux (glibc and musl), 16 on macOS, 32 on FreeBSD.</summary>
        private const int Size = 256;
        private static readonly delegate* unmanaged<int, byte*, byte*, int> sigaction = Resolve();

        internal static bool Available => sigaction != null;

        private static delegate* unmanaged<int, byte*, byte*, int> Resolve() =>
            (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()) &&
            NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "sigaction", out nint address)
                ? (delegate* unmanaged<int, byte*, byte*, int>)address
                : null;

        /// <summary>The host's handler for a signal: SIG_DFL, SIG_IGN or a function; SIG_DFL if it cannot be read.</summary>
        internal static nint Handler(int signal)
        {
            byte* action = stackalloc byte[Size];
            return sigaction(signal, null, action) == 0 ? *(nint*)action : SIG_DFL;
        }

        /// <summary>Sets SIG_DFL or SIG_IGN, with no flags and an empty mask.</summary>
        internal static void Set(int signal, nint handler)
        {
            byte* action = stackalloc byte[Size];
            new Span<byte>(action, Size).Clear();
            *(nint*)action = handler;
            sigaction(signal, action, null);
        }

        /// <summary>Gives a signal the action of another, if that one has a handler.</summary>
        internal static bool Copy(int from, int to)
        {
            byte* action = stackalloc byte[Size];
            return sigaction(from, null, action) == 0 && *(nint*)action is not (SIG_DFL or SIG_IGN) && sigaction(to, action, null) == 0;
        }
    }

    /// <summary>
    /// Reports to the program the signals from outside that the process started with ignored, once, under
    /// <see cref="signalGate"/>, before the program reads or sets a signal action or raises a signal. SIGPIPE is left out:
    /// .NET ignores it itself.
    /// </summary>
    private static void InheritDispositions()
    {
        if (dispositionsInherited) return;
        dispositionsInherited = true;
        if (!HostSignalActions.Available) return;
        for (int signal = 1; signal < 32; signal++)
            if (signal is not (SIGPIPE or SIGKILL or SIGSTOP) && ExternalSignal(signal) is not null && HostSignalActions.Handler(signal) == SIG_IGN)
            {
                signalActions[signal].Handler = SIG_IGN;
                inheritedIgnored |= Bit(signal);
            }
    }

    /// <summary>Makes the calling thread the main thread, whose mask signals from outside honor.</summary>
    private static void BecomeMainThread()
    {
        mainThread = true;
        Interlocked.Exchange(ref mainBlockedSignals, blockedSignals);
    }

    /// <summary>
    /// Sets the calling thread's signal mask. The main thread publishes its mask before it looks for pending signals, so a
    /// signal from outside that arrives meanwhile is either delivered on the signal thread or found pending here.
    /// </summary>
    private static void SetBlockedSignals(ulong mask)
    {
        ulong newlyBlocked = mask & ~blockedSignals;
        blockedSignals = mask;
        if (!mainThread) return;
        Interlocked.Exchange(ref mainBlockedSignals, mask);
        if ((newlyBlocked & HostSignals) == 0) return;
        lock (signalGate)
        {
            InheritDispositions();
            for (ulong signals = newlyBlocked & HostSignals; signals != 0; signals &= signals - 1)
            {
                int signal = System.Numerics.BitOperations.TrailingZeroCount(signals) + 1;
                if (!signalRegistrations.ContainsKey(signal)) UpdateRegistration(signal, signalActions[signal].Handler);
            }
        }
    }

    private static long SetSignalAction(int signal, SignalAction* action, SignalAction* old)
    {
        if (signal is <= 0 or > NSIG || action != null && signal is SIGKILL or SIGSTOP) return -EINVAL;
        lock (signalGate)
        {
            InheritDispositions();
            if (old != null) *old = signalActions[signal];
            if (action == null) return 0;
            signalActions[signal] = *action;
            // SIGKILL and SIGSTOP cannot be blocked, so the kernel drops them from the mask a handler runs with.
            signalActions[signal].Mask &= ~(Bit(SIGKILL) | Bit(SIGSTOP));
            UpdateRegistration(signal, action->Handler);
        }
        // An ignored signal that is pending is discarded.
        if (action->Handler == SIG_IGN || action->Handler == SIG_DFL && signal is SIGCHLD or SIGCONT or SIGURG or SIGWINCH)
        {
            pendingSignals &= ~Bit(signal);
            Interlocked.And(ref processPendingSignals, ~Bit(signal));
        }
        return 0;
    }

    /// <summary>A signal the host operating system can send (Ctrl-C, termination) as .NET names it, or null.</summary>
    private static PosixSignal? ExternalSignal(int signal) => signal switch
    {
        SIGINT => PosixSignal.SIGINT,
        SIGTERM => PosixSignal.SIGTERM,
        SIGHUP => PosixSignal.SIGHUP,
        SIGQUIT => PosixSignal.SIGQUIT,
        // Faults belong to the CLR, SIGCHLD to its process support, and real-time signals to its thread suspension.
        SIGILL or SIGTRAP or SIGBUS or SIGFPE or SIGSEGV or SIGCHLD or > 31 => null,
        // On Linux the host's signal numbers are the program's, so any other signal can be passed through raw.
        _ when OperatingSystem.IsLinux() => (PosixSignal)signal,
        _ => null
    };

    /// <summary>Connects a handler for a signal the host operating system can send to .NET's signal API.</summary>
    private static void UpdateRegistration(int signal, nint handler)
    {
        PosixSignal? external = ExternalSignal(signal);
        if (external is null) return;
        if (signalRegistrations.Remove(signal, out PosixSignalRegistration? previous)) previous.Dispose();
        bool register = handler != SIG_DFL || (Volatile.Read(ref mainBlockedSignals) & Bit(signal) & HostSignals) != 0;
        bool inherited = (inheritedIgnored & Bit(signal)) != 0;
        // A signal the process started with ignored follows the program's action on the host: ignored again, so children
        // inherit it so, and the default with no registration, so it ends the process as natively.
        if (inherited && (handler == SIG_IGN || !register))
        {
            HostSignalActions.Set(signal, handler);
            lentSignals &= ~Bit(signal);
        }
        if (!register) return;
        signalRegistrations[signal] = PosixSignalRegistration.Create(external.Value, context => context.Cancel = DeliverExternal(signal));
        // .NET installs its handler only if the signal was not ignored when it looked. Otherwise the signal gets the
        // handler .NET installs for SIGCONT when it sets up the terminal (19 on macOS and FreeBSD), straight from SIG_IGN,
        // so no signal ends the process meanwhile; without that handler it stays ignored, as before.
        if (inherited && handler != SIG_IGN && HostSignalActions.Handler(signal) is SIG_DFL or SIG_IGN)
        {
            if (HostSignalActions.Copy(OperatingSystem.IsLinux() ? SIGCONT : 19, signal)) lentSignals |= Bit(signal);
            else HostSignalActions.Set(signal, SIG_IGN);
        }
        if (handler > SIG_IGN && Interlocked.Exchange(ref signalThreadRequested, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static _ =>
            {
                lock (externalGate) MakeSignalThread();
            }, null);
    }

    /// <summary>
    /// A signal from outside, on a .NET signal thread: pending for the process while the main thread blocks it, else
    /// delivered here, as the program's signal thread. Whichever of this thread and the main thread takes the pending
    /// bit delivers the signal. False leaves the default action to .NET.
    /// </summary>
    private static bool DeliverExternal(int signal)
    {
        ulong bit = Bit(signal);
        Interlocked.Or(ref processPendingSignals, bit);
        if ((Volatile.Read(ref mainBlockedSignals) & bit) != 0) return true;
        if ((Interlocked.And(ref processPendingSignals, ~bit) & bit) == 0) return true;
        nint handler;
        bool lent;
        lock (signalGate) (handler, lent) = (signalActions[signal].Handler, (lentSignals & bit) != 0);
        // .NET's default action for a signal with a lent handler is to ignore it, so Deliver takes the default action.
        if (handler == SIG_DFL && !lent) return false;
        if (handler == SIG_IGN) return true;
        lock (externalGate)
        {
            MakeSignalThread();
            // A thread-pool thread may carry thread state of its own (a call into a library that embeds the C library).
            nint savedPointer = threadPointer;
            int savedId = threadId;
            threadPointer = signalThreadPointer;
            threadId = signalThreadId;
            try { Deliver(signal); }
            finally
            {
                threadPointer = savedPointer;
                threadId = savedId;
            }
        }
        return true;
    }

    /// <summary>
    /// Makes the signal thread's musl descriptor and thread id on the calling .NET thread, once, under
    /// <see cref="externalGate"/>; the descriptor lasts as long as the process. An image that does not link the musl
    /// port's thread attachment (it installs no handler through sigaction) lends the main thread's descriptor instead.
    /// </summary>
    private static void MakeSignalThread()
    {
        if (signalThreadPointer != 0) return;
        nint savedPointer = threadPointer;
        int savedId = threadId;
        threadPointer = 0;
        threadId = 0;
        bool attached = NativeCallbacks.AttachThread() != 0;
        signalThreadId = CurrentThreadId;
        signalThreadPointer = attached ? threadPointer : processThreadPointer;
        threadPointer = savedPointer;
        threadId = savedId;
    }

    private static long SignalMask(int how, ulong* set, ulong* old)
    {
        if (old != null) *old = blockedSignals;
        if (set == null) return 0;
        ulong mask = *set & ~(Bit(SIGKILL) | Bit(SIGSTOP));
        if (how is not (SIG_BLOCK or SIG_UNBLOCK or SIG_SETMASK)) return -EINVAL;
        SetBlockedSignals(how switch
        {
            SIG_BLOCK => blockedSignals | mask,
            SIG_UNBLOCK => blockedSignals & ~mask,
            _ => mask
        });
        DeliverPending();
        return 0;
    }

    /// <summary>The calling thread's signal mask, for sigsetjmp and siglongjmp in portable mode (NonLocalJumps).</summary>
    internal static ulong BlockedSignals
    {
        get => blockedSignals;
        set
        {
            SetBlockedSignals(value & ~(Bit(SIGKILL) | Bit(SIGSTOP)));
            DeliverPending();
        }
    }

    private static long PendingSignals(ulong* set)
    {
        *set = pendingSignals | Volatile.Read(ref processPendingSignals);
        return 0;
    }

    private static void DeliverPending()
    {
        for (ulong ready; (ready = pendingSignals & ~blockedSignals) != 0;)
        {
            int signal = System.Numerics.BitOperations.TrailingZeroCount(ready) + 1;
            pendingSignals &= ~Bit(signal);
            Deliver(signal);
        }
        if (!mainThread) return;
        for (ulong ready; (ready = Volatile.Read(ref processPendingSignals) & ~blockedSignals) != 0;)
        {
            int signal = System.Numerics.BitOperations.TrailingZeroCount(ready) + 1;
            if ((Interlocked.And(ref processPendingSignals, ~Bit(signal)) & Bit(signal)) != 0) Deliver(signal);
        }
    }

    /// <summary>kill, tkill and tgkill aimed at this process: a blocked signal stays pending, others are delivered at once.</summary>
    private static long Raise(int signal)
    {
        if (signal == 0) return 0;
        if (signal is < 0 or > NSIG) return -EINVAL;
        if ((blockedSignals & Bit(signal)) != 0 && signal is not (SIGKILL or SIGSTOP))
        {
            pendingSignals |= Bit(signal);
            return 0;
        }
        Deliver(signal);
        return 0;
    }

    private static void Deliver(int signal)
    {
        SignalAction action;
        lock (signalGate)
        {
            InheritDispositions();
            action = signalActions[signal];
            if ((action.Flags & SA_RESETHAND) != 0 && action.Handler > SIG_IGN) signalActions[signal] = default;
        }
        if (action.Handler == SIG_IGN) return;
        if (action.Handler == SIG_DFL)
        {
            if (signal is SIGCHLD or SIGCONT or SIGURG or SIGWINCH) return;      // default action: ignore
            Console.Out.Flush();
            Console.Error.WriteLine(signal == SIGABRT ? "Aborted" : $"Terminated by signal {signal}");
            if (signal == SIGABRT) WriteCallStack();
            Environment.Exit(128 + signal);
        }
        ulong saved = blockedSignals;
        SetBlockedSignals(blockedSignals | action.Mask | ((action.Flags & SA_NODEFER) == 0 ? Bit(signal) : 0));
        // The mask is restored when the handler returns, as sigreturn does. A handler that leaves another way keeps its
        // mask, or the one siglongjmp restored, as natively.
        bool returned = false;
        try
        {
            if ((action.Flags & SA_SIGINFO) == 0)
                ((delegate* managed<int, void>)action.Handler)(signal);
            else
            {
                // siginfo_t (128 bytes): si_signo, si_errno, si_code, then si_pid and si_uid; an empty ucontext_t.
                byte* information = stackalloc byte[128];
                byte* context = stackalloc byte[1024];
                new Span<byte>(information, 128).Clear();
                new Span<byte>(context, 1024).Clear();
                ((int*)information)[0] = signal;
                ((int*)information)[2] = SI_TKILL;
                ((int*)information)[4] = Environment.ProcessId;
                ((int*)information)[5] = UserId;
                ((delegate* managed<int, nint, nint, void>)action.Handler)(signal, (nint)information, (nint)context);
            }
            returned = true;
        }
        finally
        {
            if (returned) SetBlockedSignals(saved);
        }
        DeliverPending();
    }

    /// <summary>The translated (C, C++ or Fortran) frames of the current thread, innermost first, for abort.</summary>
    private static void WriteCallStack()
    {
        IEnumerable<string> frames = new StackTrace().GetFrames()
            .Select(frame => frame.GetMethod())
            .Where(method => method?.DeclaringType?.Name == "Program" && method.Module.Assembly != typeof(HostSyscalls).Assembly)
            .Select(method => method!.Name).Take(64);
        string text = string.Join(Environment.NewLine, frames.Select(name => "    at " + name));
        if (text.Length > 0) Console.Error.WriteLine("C call stack:" + Environment.NewLine + text);
    }

    private static long ExitProcess(int status)
    {
        Console.Out.Flush();
        if (Environment.GetEnvironmentVariable("LLVMNET_CHECK_DESCRIPTORS") == "1") ReportOpenDescriptors();
        Environment.Exit(status & 0xff);
        return 0;
    }

    /// <summary>With LLVMNET_CHECK_DESCRIPTORS=1, descriptors above 2 still open at exit are reported.</summary>
    private static void ReportOpenDescriptors()
    {
        List<string> open;
        lock (gate)
            open = descriptors.Where(entry => entry.Key > 2)
                .Select(entry => $"{entry.Key} ({entry.Value.File.Path ?? entry.Value.File.Kind.ToString().ToLowerInvariant()})").ToList();
        if (open.Count > 0) Console.Error.WriteLine($"llvmnet: {open.Count} descriptors open at exit: {string.Join(", ", open)}");
    }

    private sealed class Child(Process process, Task exited)
    {
        internal readonly Process Process = process;
        internal readonly Task Exited = exited;
        /// <summary>The threads copying the child's standard output and error, which wait4 lets finish.</summary>
        internal Task[] Outputs = [];
    }

    /// <summary>The children not yet reaped, by process id; its monitor is pulsed when one exits.</summary>
    private static readonly Dictionary<int, Child> children = [];

    /// <summary>
    /// Starts a host process for musl's posix_spawn (ports/musl/src/process/llvmnet/posix_spawn.c). <paramref name="streams"/>
    /// holds the descriptors the child's standard input, output and error come from after the spawn file actions, or -1 for
    /// closed; descriptors other than the original console streams are connected by copying threads. Returns 0 or an errno.
    /// </summary>
    [CExport("__llvmnet_spawn")]
    public static int Spawn(nint pid, nint path, int search, nint arguments, nint environment, nint streams, nint directory)
    {
        try
        {
            string program = Text(path);
            string? executable = FindExecutable(program, search != 0, environment);
            if (executable is null) return ENOENT;
            // An llvmnet launcher starts its payload with dotnet directly, as the script would (Windows cannot run the
            // script), and the child sees the argv[0] it was given, as a native child does.
            string? payload = Launchers.Payload(executable);
            bool hasArgv0 = arguments != 0 && *(nint*)arguments != 0;
            string argv0 = hasArgv0 ? Text(*(nint*)arguments) : program;
            ProcessStartInfo start = payload is null ? new ProcessStartInfo(executable) : Launchers.Start(executable, payload, argv0);
            start.UseShellExecute = false;
            start.WorkingDirectory = directory != 0 ? Path.GetFullPath(HostPaths.ToHost(Text(directory))) : Directory.GetCurrentDirectory();
            // An empty argv (argv[0] null) has no further arguments.
            for (nint* argument = (nint*)arguments + 1; hasArgv0 && *argument != 0; argument++)
                start.ArgumentList.Add(Text(*argument));
            if (environment != 0)
            {
                string? argv0Variable = start.Environment.TryGetValue("LLVMNET_ARGV0", out string? given) ? given : null;
                string? exeVariable = start.Environment.TryGetValue("LLVMNET_EXE", out string? self) ? self : null;
                start.Environment.Clear();
                foreach (string variable in Strings(environment))
                {
                    int separator = variable.IndexOf('=');
                    if (separator > 0) start.Environment[variable[..separator]] = variable[(separator + 1)..];
                }
                if (payload is not null)
                {
                    start.Environment["LLVMNET_ARGV0"] = argv0Variable;
                    start.Environment["LLVMNET_EXE"] = exeVariable;
                }
            }
            OpenFile?[] sources = new OpenFile?[3];
            bool[] redirected = new bool[3];
            // The copying threads keep their descriptions open, as the child's own descriptors would. Each is retained with
            // its lookup, so a close on another thread cannot dispose the stream in between.
            for (int stream = 0; stream < 3; stream++)
            {
                int descriptor = ((int*)streams)[stream];
                if (descriptor < 0) { redirected[stream] = true; continue; }
                if (RetainDescriptor(descriptor) is not OpenFile source)
                {
                    for (int earlier = 0; earlier < stream; earlier++)
                        if (sources[earlier] is not null) Release(sources[earlier]!);
                    throw new HostException(EBADF);
                }
                sources[stream] = source;
                redirected[stream] = source is not { Kind: FileKind.Console } || source.Console != stream;
            }
            // A console stream the child inherits as it is needs no reference.
            for (int stream = 0; stream < 3; stream++)
                if (!redirected[stream] && sources[stream] is not null) Release(sources[stream]!);
            start.RedirectStandardInput = redirected[0];
            start.RedirectStandardOutput = redirected[1];
            start.RedirectStandardError = redirected[2];
            Process process;
            try { process = Process.Start(start) ?? throw new HostException(ENOEXEC); }
            catch
            {
                for (int stream = 0; stream < 3; stream++)
                    if (redirected[stream] && sources[stream] is not null) Release(sources[stream]!);
                throw;
            }
            var child = new Child(process, process.WaitForExitAsync());
            if (redirected[0]) Task.Run(() => FeedInput(sources[0], process.StandardInput.BaseStream, child.Exited));
            child.Outputs =
            [
                redirected[1] ? Task.Run(() => DrainOutput(process.StandardOutput.BaseStream, sources[1])) : Task.CompletedTask,
                redirected[2] ? Task.Run(() => DrainOutput(process.StandardError.BaseStream, sources[2])) : Task.CompletedTask,
            ];
            lock (children) children[process.Id] = child;
            child.Exited.ContinueWith(_ => { lock (children) Monitor.PulseAll(children); }, TaskScheduler.Default);
            *(int*)pid = process.Id;
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException)
        {
            return Errno(error);
        }
    }

    private static List<string> Strings(nint vector)
    {
        List<string> result = [];
        for (nint* entry = (nint*)vector; *entry != 0; entry++) result.Add(Text(*entry));
        return result;
    }

    /// <summary>
    /// execvp's search: a name without a slash is looked up in PATH (from the child's environment), others are paths.
    /// /proc/self/exe starts the program's own executable (the launcher), as it does natively, not the dotnet host.
    /// </summary>
    internal static string? FindExecutable(string program, bool search, nint environment)
    {
        if (HostPaths.IsExecutableLink(program) && ProcessRuntime.Executable is string self) return self;
        // Windows spells the variable Path, and its names ignore case.
        StringComparison names = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string? path = environment == 0 ? Environment.GetEnvironmentVariable("PATH")
            : Strings(environment).FirstOrDefault(variable => variable.StartsWith("PATH=", names))?[5..];
        if (program.Contains('/') || OperatingSystem.IsWindows() && program.Contains('\\') || !search)
        {
            string full = Path.GetFullPath(HostPaths.ToHost(program));
            if (File.Exists(full)) return full;
            if (OperatingSystem.IsWindows() && WindowsLauncher(full) is string launcher) return launcher;
            return OperatingSystem.IsWindows() ? WindowsShell(program, path) : null;
        }
        // As execvp searches: an empty entry is the current directory, and a file that cannot be executed is passed over,
        // though named when nothing else is found, so that starting it fails with EACCES.
        string? notExecutable = null;
        foreach (string directory in (path ?? "/usr/local/bin:/bin:/usr/bin").Split(Path.PathSeparator))
        {
            string candidate = Path.Combine(directory.Length == 0 ? "." : directory, program);
            if (OperatingSystem.IsWindows())
            {
                foreach (string extension in WindowsExtensions)
                    if (File.Exists(candidate + extension)) return candidate + extension;
                if (WindowsLauncher(candidate) is string launcher) return launcher;
                continue;
            }
            if (!File.Exists(candidate)) continue;
            if ((File.GetUnixFileMode(candidate) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                return candidate;
            notExecutable ??= candidate;
        }
        return notExecutable;
    }

    /// <summary>The names a Windows program is found under: the name as given, then with the default PATHEXT's extensions in its order.</summary>
    private static readonly string[] WindowsExtensions = ["", ".com", ".exe", ".bat"];

    /// <summary>On Windows, the llvmnet launcher <paramref name="path"/>.cmd, which a program names without the extension as it would a .exe.</summary>
    private static string? WindowsLauncher(string path) => File.Exists(path + ".cmd") && Launchers.Payload(path + ".cmd") is not null ? path + ".cmd" : null;

    /// <summary>
    /// Windows has no /bin/sh, which system and popen run. The shell of the same name from Git for Windows (or MSYS2 or
    /// Cygwin) stands in: sh.exe or bash.exe on PATH, else beside the git.exe on PATH as Git for Windows lays them out.
    /// </summary>
    private static string? WindowsShell(string program, string? path)
    {
        if (program is not ("/bin/sh" or "/usr/bin/sh" or "/bin/bash" or "/usr/bin/bash")) return null;
        string name = Path.GetFileName(program) + ".exe";
        string[] directories = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string directory in directories)
            if (File.Exists(Path.Combine(directory, name))) return Path.Combine(directory, name);
        foreach (string directory in directories)
        {
            if (!File.Exists(Path.Combine(directory, "git.exe"))) continue;
            string? root = Path.GetDirectoryName(Path.GetFullPath(directory));
            foreach (string candidate in new[] { "bin", Path.Combine("usr", "bin") })
                if (root is not null && File.Exists(Path.Combine(root, candidate, name))) return Path.Combine(root, candidate, name);
        }
        return null;
    }

    /// <summary>
    /// Copies a descriptor's data to the child's standard input until the descriptor ends, the child stops reading or the
    /// child exits: a pipe whose write end the parent keeps open would otherwise hold the copy, and its read end, forever.
    /// </summary>
    private static void FeedInput(OpenFile? source, Stream input, Task exited)
    {
        byte[] buffer = new byte[65536];
        Pipe? pipe = source?.Pipe;
        // The child's exit wakes a copy waiting for the pipe.
        if (pipe is not null) exited.ContinueWith(_ => { lock (pipe) Monitor.PulseAll(pipe); }, TaskScheduler.Default);
        try
        {
            while (source is not null && !exited.IsCompleted)
            {
                long count;
                if (pipe is null) count = source.Stream?.Read(buffer) ?? 0;
                else if ((count = pipe.Read(buffer, true)) == -EAGAIN)
                {
                    lock (pipe)
                        if (pipe.Readiness(false) == 0 && !exited.IsCompleted) Monitor.Wait(pipe);
                    continue;
                }
                if (count <= 0) break;
                input.Write(buffer, 0, (int)count);
                input.Flush();
            }
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or ObjectDisposedException) { }
        finally
        {
            try { input.Dispose(); } catch (IOException) { }
            if (source is not null) Release(source);
        }
    }

    /// <summary>
    /// Copies the child's standard output or error to its descriptor until the child closes it. When the descriptor can no
    /// longer be written (a pipe without readers, a write error), the rest is read and dropped, so the child is never
    /// stopped by a full pipe; natively its own write would fail.
    /// </summary>
    private static void DrainOutput(Stream output, OpenFile? target)
    {
        byte[] buffer = new byte[65536];
        bool writable = target is not null;
        try
        {
            for (int count; (count = output.Read(buffer)) > 0;)
            {
                if (!writable) continue;
                try
                {
                    if (target!.Pipe is Pipe pipe) writable = pipe.Write(buffer.AsSpan(0, count), false) >= 0;
                    else if (target.Stream is Stream stream)
                        lock (stream)
                        {
                            if ((target.Flags & O_APPEND) != 0 && stream.CanSeek) stream.Seek(0, SeekOrigin.End);
                            stream.Write(buffer, 0, count);
                            stream.Flush();
                        }
                }
                catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    writable = false;
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        finally
        {
            if (target is not null) Release(target);
        }
    }

    /// <summary>
    /// wait4: reaps a child started by __llvmnet_spawn, the one <paramref name="pid"/> names or, for -1, 0 or the process
    /// group's negated id, whichever child exits first, including one started while this call waits. Each child is reaped
    /// once: another wait4 for it then fails with ECHILD. The status encodes its exit code as WEXITSTATUS; the resource
    /// usage is reported as zero.
    /// </summary>
    private static long Wait(int pid, int* status, int options, long* usage)
    {
        if ((options & ~(WNOHANG | WUNTRACED | WCONTINUED | WNOTHREAD | WALL | WCLONE)) != 0) return -EINVAL;
        // Every child is in this process's group, whose id is the process id.
        if (pid < -1 && -pid != Environment.ProcessId) return -ECHILD;
        Child? child;
        lock (children)
            while (true)
            {
                child = pid > 0 ? children.GetValueOrDefault(pid) : children.Values.FirstOrDefault(candidate => candidate.Exited.IsCompleted);
                if (pid > 0 ? child is null : children.Count == 0) return -ECHILD;
                if (child is not null && child.Exited.IsCompleted)
                {
                    children.Remove(child.Process.Id);
                    break;
                }
                if ((options & WNOHANG) != 0) return 0;
                Monitor.Wait(children);
            }
        // The output the child wrote is in its descriptors before wait4 returns, as it would be natively.
        Task.WaitAll(child.Outputs);
        if (status != null) *status = (child.Process.ExitCode & 0xff) << 8;
        if (usage != null) new Span<byte>(usage, 144).Clear();
        int id = child.Process.Id;
        child.Process.Dispose();
        return id;
    }

    private static string UserName => Environment.UserName.Replace(':', '_');
    private static string HomeDirectory => Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The synthetic /etc/passwd: root and the one user every portable program runs as.</summary>
    // The home directory in the program's form: a Windows drive's colon would end the field.
    internal static string PasswordFile() =>
        $"root:x:0:0:root:/root:/bin/sh\n{UserName}:x:{UserId}:{GroupId}:{UserName}:{HostPaths.ToProgram(HomeDirectory)}:/bin/sh\n";

    private static string GroupFile() => $"root:x:0:\n{UserName}:x:{GroupId}:\n";

    private static long Groups(int count, uint* list)
    {
        if (count == 0) return 1;
        if (count < 0) return -EINVAL;
        list[0] = GroupId;
        return 1;
    }

    private static long Name(byte* buffer)
    {
        string[] fields =
        [
            OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "Darwin" : OperatingSystem.IsWindows() ? "Windows" : RuntimeInformation.OSDescription,
            Environment.MachineName, Environment.OSVersion.Version.ToString(), "llvmnet dotnet64-v2",
            RuntimeInformation.OSArchitecture switch { Architecture.X64 => "x86_64", Architecture.Arm64 => "aarch64", var other => other.ToString().ToLowerInvariant() },
            "(none)"
        ];
        // struct utsname: six fields of 65 bytes each.
        new Span<byte>(buffer, 65 * 6).Clear();
        for (int index = 0; index < fields.Length; index++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(fields[index]);
            bytes.AsSpan(0, Math.Min(bytes.Length, 64)).CopyTo(new Span<byte>(buffer + 65 * index, 64));
        }
        return 0;
    }

    /// <summary>Soft and hard limits per resource. RLIMIT_NOFILE bounds descriptor numbers; RLIMIT_AS and RLIMIT_DATA bound mapped memory.</summary>
    private static readonly ulong[,] resourceLimits = CreateLimits();

    private static ulong[,] CreateLimits()
    {
        var limits = new ulong[RLIMIT_COUNT, 2];
        for (int resource = 0; resource < RLIMIT_COUNT; resource++) limits[resource, 0] = limits[resource, 1] = RLIM_INFINITY;
        (limits[RLIMIT_STACK, 0], limits[RLIMIT_STACK, 1]) = StackLimits();
        limits[RLIMIT_NOFILE, 0] = 1024;
        limits[RLIMIT_NOFILE, 1] = 1UL << 20;
        return limits;
    }

    /// <summary>
    /// RLIMIT_STACK as the operating system set it for this process, which is the main thread's stack on Linux and what
    /// LLVM's OpenMP runtime sizes its workers by; 8 MB, Linux's usual default, where the host cannot tell.
    /// </summary>
    private static (ulong Soft, ulong Hard) StackLimits()
    {
        if (OperatingSystem.IsLinux())
            try
            {
                // "Max stack size            8388608              unlimited            bytes"
                foreach (string line in File.ReadLines("/proc/self/limits"))
                    if (line.StartsWith("Max stack size", StringComparison.Ordinal))
                    {
                        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        return (Parse(fields[3]), Parse(fields[4]));
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        return (8UL << 20, RLIM_INFINITY);
        static ulong Parse(string field) => field == "unlimited" ? RLIM_INFINITY : ulong.Parse(field, System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static ulong SoftLimit(int resource)
    {
        lock (resourceLimits) return resourceLimits[resource, 0];
    }

    /// <summary>getrlimit, setrlimit and prlimit64 for this process; raising a hard limit is not permitted, as for an unprivileged user.</summary>
    private static long ResourceLimit(int resource, ulong* limit, ulong* old)
    {
        if (resource is < 0 or >= RLIMIT_COUNT) return -EINVAL;
        lock (resourceLimits)
        {
            if (old != null) (old[0], old[1]) = (resourceLimits[resource, 0], resourceLimits[resource, 1]);
            if (limit == null) return 0;
            if (limit[0] > limit[1]) return -EINVAL;
            if (limit[1] > resourceLimits[resource, 1]) return -EPERM;
            (resourceLimits[resource, 0], resourceLimits[resource, 1]) = (limit[0], limit[1]);
        }
        return 0;
    }

    /// <summary>getrusage: CPU times and peak resident size of this process (also for RUSAGE_THREAD); children report zero.</summary>
    private static long ResourceUsage(int who, long* usage)
    {
        if (who is not (RUSAGE_SELF or RUSAGE_CHILDREN or RUSAGE_THREAD)) return -EINVAL;
        new Span<byte>(usage, 144).Clear();
        if (who == RUSAGE_CHILDREN) return 0;
        using Process process = Process.GetCurrentProcess();
        WriteTimeval(usage, process.UserProcessorTime);
        WriteTimeval(usage + 2, process.PrivilegedProcessorTime);
        usage[4] = process.PeakWorkingSet64 / 1024;                     // ru_maxrss in KiB
        return 0;

        static void WriteTimeval(long* target, TimeSpan time)
        {
            target[0] = Math.DivRem(time.Ticks, TimeSpan.TicksPerSecond, out long remainder);
            target[1] = remainder / 10;
        }
    }

    /// <summary>sysinfo: uptime and memory sizes as .NET reports them, in bytes (mem_unit 1).</summary>
    private static long SystemInformation(byte* information)
    {
        new Span<byte>(information, 112).Clear();
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        *(long*)information = Environment.TickCount64 / 1000;
        *(ulong*)(information + 32) = (ulong)total;
        using (Process process = Process.GetCurrentProcess())
            *(ulong*)(information + 40) = (ulong)Math.Max(0, total - process.WorkingSet64);
        *(ushort*)(information + 80) = 1;
        *(uint*)(information + 104) = 1;
        return 0;
    }

    /// <summary>times: CPU time in clock ticks of 1/100 s; the result is the uptime in ticks.</summary>
    private static long ProcessTimes(long* times)
    {
        if (times != null)
        {
            using Process process = Process.GetCurrentProcess();
            times[0] = process.UserProcessorTime.Ticks / 100_000;
            times[1] = process.PrivilegedProcessorTime.Ticks / 100_000;
            times[2] = times[3] = 0;
        }
        return Environment.TickCount64 / 10;
    }
}
