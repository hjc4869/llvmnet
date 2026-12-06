using System.ComponentModel;
using System.Runtime.InteropServices;
using static LlvmNet.Runtime.Linux;

namespace LlvmNet.Runtime;

/// <summary>
/// The host layer under musl in the portable sysroot (contract in docs/dev/host-abi.md). musl's
/// arch/llvmnet/syscall_arch.h sends every system call to <see cref="Syscall"/>, whose numbers, arguments, layouts
/// and -errno results follow Linux x86-64, so musl runs unmodified. It uses .NET APIs only and behaves the same on
/// every .NET host.
/// </summary>
public static unsafe partial class HostSyscalls
{
    /// <summary>One service the host cannot provide: the calls, the errno they return and the reason, for docs/user/limitations.md.</summary>
    internal sealed record UnavailableService(string Area, string Calls, string Errno, string Reason, params Linux.Syscall[] Numbers);

    /// <summary>
    /// The services .NET cannot provide, refused by name with the errno a program sees. Everything else that is not
    /// implemented returns -ENOSYS without a name. scripts/limitations.py generates the user-facing table from this
    /// list through "llvmnet --print-host-limitations" (TC-17); docs/dev/host-abi.md states the contract.
    /// </summary>
    internal static readonly UnavailableService[] Unavailable =
    [
        new("Processes", "fork, vfork, clone, clone3", "ENOSYS", ".NET cannot duplicate a process or create a raw thread; posix_spawn, system and popen start child processes, and pthread_create goes through the host's thread entry point", Linux.Syscall.Fork, Linux.Syscall.Vfork, Linux.Syscall.Clone, Linux.Syscall.Clone3),
        new("Processes", "execve, execveat", "ENOSYS", "a .NET process cannot replace its image; posix_spawn starts the program as a child", Linux.Syscall.Execve, Linux.Syscall.Execveat),
        new("Processes", "setpgid, setsid", "EPERM", "process groups and sessions are not controllable from .NET; getpgrp and getsid report the process id", Linux.Syscall.Setpgid, Linux.Syscall.Setsid),
        new("Processes", "ptrace, personality, chroot, mount, umount2, unshare, seccomp", "ENOSYS", "no process tracing, execution domains, root changes, mounts, namespaces or system-call filters in a managed process", Linux.Syscall.Ptrace, Linux.Syscall.Personality, Linux.Syscall.Chroot, Linux.Syscall.Mount, Linux.Syscall.Umount2, Linux.Syscall.Unshare, Linux.Syscall.Seccomp),
        new("Processes", "sched_setaffinity", "ENOSYS", "managed threads have no processor affinity; sched_getaffinity reports the processors .NET uses", Linux.Syscall.SchedSetaffinity),
        new("Processes", "process_vm_readv, process_vm_writev", "ENOSYS", "another process's memory is not reachable", Linux.Syscall.ProcessVmReadv, Linux.Syscall.ProcessVmWritev),
        new("Sockets", "socket, socketpair, connect, bind, listen, accept, accept4, send and receive calls, shutdown, getsockname, getpeername, setsockopt, getsockopt", "ENOSYS", "sockets are not provided in 1.0 (LC-13); a later release may implement them over .NET sockets", Linux.Syscall.Socket, Linux.Syscall.Socketpair, Linux.Syscall.Connect, Linux.Syscall.Bind, Linux.Syscall.Listen, Linux.Syscall.Accept, Linux.Syscall.Accept4, Linux.Syscall.Sendto, Linux.Syscall.Recvfrom, Linux.Syscall.Sendmsg, Linux.Syscall.Recvmsg, Linux.Syscall.Shutdown, Linux.Syscall.Getsockname, Linux.Syscall.Getpeername, Linux.Syscall.Setsockopt, Linux.Syscall.Getsockopt),
        new("File system", "link, linkat", "EPERM", ".NET cannot create hard links (LC-30)", Linux.Syscall.Link, Linux.Syscall.Linkat),
        new("File system", "mknod, mknodat", "EPERM", "no device files or named pipes; an existing FIFO is reported as a regular file (LC-30)", Linux.Syscall.Mknod, Linux.Syscall.Mknodat),
        new("File system", "setxattr, getxattr, listxattr, removexattr and their l- and f- forms", "ENOSYS", "extended attributes have no .NET interface", Linux.Syscall.Setxattr, Linux.Syscall.Lsetxattr, Linux.Syscall.Fsetxattr, Linux.Syscall.Getxattr, Linux.Syscall.Lgetxattr, Linux.Syscall.Fgetxattr, Linux.Syscall.Listxattr, Linux.Syscall.Llistxattr, Linux.Syscall.Flistxattr, Linux.Syscall.Removexattr, Linux.Syscall.Lremovexattr, Linux.Syscall.Fremovexattr),
        new("File system", "inotify_init, inotify_init1, inotify_add_watch, inotify_rm_watch", "ENOSYS", "file-system notification is not provided", Linux.Syscall.InotifyInit, Linux.Syscall.InotifyInit1, Linux.Syscall.InotifyAddWatch, Linux.Syscall.InotifyRmWatch),
        new("File system", "splice, tee, vmsplice", "ENOSYS", "pipe-to-pipe and pipe-to-memory transfers are not provided; read and write work on pipes", Linux.Syscall.Splice, Linux.Syscall.Tee, Linux.Syscall.Vmsplice),
        new("Descriptors", "epoll_create, epoll_create1, epoll_ctl, epoll_wait, epoll_pwait", "ENOSYS", "no epoll; poll, ppoll, select and pselect work on pipes and files", Linux.Syscall.EpollCreate, Linux.Syscall.EpollCreate1, Linux.Syscall.EpollCtl, Linux.Syscall.EpollWait, Linux.Syscall.EpollPwait),
        new("Descriptors", "eventfd, eventfd2, signalfd, signalfd4, timerfd_create, memfd_create, userfaultfd, io_uring_setup", "ENOSYS", "these descriptor kinds have no .NET equivalent; pipes serve as wake-up descriptors", Linux.Syscall.Eventfd, Linux.Syscall.Eventfd2, Linux.Syscall.Signalfd, Linux.Syscall.Signalfd4, Linux.Syscall.TimerfdCreate, Linux.Syscall.MemfdCreate, Linux.Syscall.Userfaultfd, Linux.Syscall.IoUringSetup),
        new("Interprocess communication", "shmget, shmat, shmdt, shmctl, semget, semop, semctl, msgget, msgsnd, msgrcv, msgctl, mq_open", "ENOSYS", "System V and POSIX message queues, semaphores and shared memory are not provided (LC-30); shared file mappings within one process work", Linux.Syscall.Shmget, Linux.Syscall.Shmat, Linux.Syscall.Shmdt, Linux.Syscall.Shmctl, Linux.Syscall.Semget, Linux.Syscall.Semop, Linux.Syscall.Semctl, Linux.Syscall.Msgget, Linux.Syscall.Msgsnd, Linux.Syscall.Msgrcv, Linux.Syscall.Msgctl, Linux.Syscall.MqOpen),
        new("Timers", "timer_create", "ENOSYS", "POSIX interval timers that deliver signals are not provided; nanosleep, clock_nanosleep and alarm-free waits work", Linux.Syscall.TimerCreate),
    ];

    /// <summary>One tab-separated line per refused service (area, calls, errno, reason), for "llvmnet --print-host-limitations".</summary>
    public static IEnumerable<string> DescribeUnavailable() => Unavailable.Select(service => $"{service.Area}\t{service.Calls}\t{service.Errno}\t{service.Reason}");

    /// <summary>The errno of each refused system call, indexed by number (0 for the others): consulted on every call.</summary>
    private static readonly int[] unavailable = RefusedNumbers();

    private static int[] RefusedNumbers()
    {
        var numbers = new int[512];
        foreach (UnavailableService service in Unavailable)
            foreach (Linux.Syscall number in service.Numbers)
                numbers[(int)number] = service.Errno == "EPERM" ? EPERM : ENOSYS;
        return numbers;
    }

    [CExport("__llvmnet_syscall")]
    public static long Syscall(long number, long a, long b, long c, long d, long e, long f)
    {
        try
        {
            if ((ulong)number < (ulong)unavailable.Length && unavailable[number] is int refused and not 0) return -refused;
            return (Linux.Syscall)number switch
            {
                Linux.Syscall.Read => Read((int)a, (nint)b, c),
                Linux.Syscall.Write => Write((int)a, (nint)b, c),
                Linux.Syscall.Open => Open(AT_FDCWD, (nint)a, (int)b, (int)c),
                Linux.Syscall.Close => Close((int)a),
                Linux.Syscall.Stat => StatPath(AT_FDCWD, (nint)a, (nint)b, 0),
                Linux.Syscall.Fstat => (int)a == AT_FDCWD ? -EBADF : StatPath((int)a, 0, (nint)b, AT_EMPTY_PATH),
                Linux.Syscall.Lstat => StatPath(AT_FDCWD, (nint)a, (nint)b, AT_SYMLINK_NOFOLLOW),
                Linux.Syscall.Poll => Poll((PollDescriptor*)a, (int)b, (int)c),
                Linux.Syscall.Lseek => Seek((int)a, b, (int)c),
                Linux.Syscall.Mmap => Map((nint)a, b, (int)c, (int)d, (int)e, f),
                Linux.Syscall.Mprotect or Linux.Syscall.Mlock or Linux.Syscall.Munlock or Linux.Syscall.Mlockall or
                    Linux.Syscall.Munlockall => 0,                     // no memory protection or paging control
                Linux.Syscall.Munmap => Unmap((nint)a, b),
                Linux.Syscall.Brk => 0,                                // report no heap; the C library's allocator never asks
                Linux.Syscall.RtSigaction => SetSignalAction((int)a, (SignalAction*)b, (SignalAction*)c),
                Linux.Syscall.RtSigprocmask => SignalMask((int)a, (ulong*)b, (ulong*)c),
                Linux.Syscall.Ioctl => Control((int)a, b, (nint)c),
                Linux.Syscall.Pread64 => ReadAt((int)a, (nint)b, c, d),
                Linux.Syscall.Pwrite64 => WriteAt((int)a, (nint)b, c, d),
                Linux.Syscall.Sendfile => CopyRange((int)b, (nint)c, (int)a, 0, d, fileRange: false),
                Linux.Syscall.CopyFileRange => f != 0 ? -EINVAL : CopyRange((int)a, (nint)b, (int)c, (nint)d, e, fileRange: true),
                Linux.Syscall.Readv => Vector((int)a, (nint)b, (int)c, read: true, offset: null),
                Linux.Syscall.Writev => Vector((int)a, (nint)b, (int)c, read: false, offset: null),
                Linux.Syscall.Preadv => d < 0 ? -EINVAL : Vector((int)a, (nint)b, (int)c, read: true, offset: d),
                Linux.Syscall.Pwritev => d < 0 ? -EINVAL : Vector((int)a, (nint)b, (int)c, read: false, offset: d),
                // preadv2 and pwritev2 at offset -1 use and move the descriptor's offset.
                Linux.Syscall.Preadv2 => d < -1 ? -EINVAL : Vector((int)a, (nint)b, (int)c, read: true, offset: d == -1 ? null : d, (int)f),
                Linux.Syscall.Pwritev2 => d < -1 ? -EINVAL : Vector((int)a, (nint)b, (int)c, read: false, offset: d == -1 ? null : d, (int)f),
                Linux.Syscall.Access => Access(AT_FDCWD, (nint)a, (int)b, 0),
                Linux.Syscall.Pipe => CreatePipe((int*)a, 0),
                Linux.Syscall.Pipe2 => CreatePipe((int*)a, (int)b),
                Linux.Syscall.Select => Select((int)a, (ulong*)b, (ulong*)c, (ulong*)d, e == 0 ? -1 : MillisecondsFromTimeval((long*)e)),
                Linux.Syscall.Pselect6 => Pselect((int)a, (ulong*)b, (ulong*)c, (ulong*)d, (Timespec*)e, (long*)f),
                Linux.Syscall.Ppoll => Ppoll((PollDescriptor*)a, (int)b, (Timespec*)c, (ulong*)d, e),
                Linux.Syscall.SchedYield => Yield(),
                Linux.Syscall.Mremap => Remap((nint)a, b, c, (int)d),
                Linux.Syscall.Msync => Synchronize((nint)a, b, (int)c),
                Linux.Syscall.Madvise => Advise((nint)a, b, (int)c),
                Linux.Syscall.Dup => Duplicate((int)a, null, 0),
                Linux.Syscall.Dup2 => (int)a == (int)b ? (Lookup((int)a) is null ? -EBADF : b) : Duplicate((int)a, (int)b, 0),
                Linux.Syscall.Dup3 => (int)a == (int)b ? -EINVAL : Duplicate((int)a, (int)b, (int)c),
                Linux.Syscall.Nanosleep => Sleep((Timespec*)a, (Timespec*)b),
                Linux.Syscall.Getpid => Environment.ProcessId,
                Linux.Syscall.Exit => ExitThread((int)a),
                Linux.Syscall.Wait4 => Wait((int)a, (int*)b, (int)c, (long*)d),
                Linux.Syscall.Kill => (int)a == Environment.ProcessId || (int)a == 0 || (int)a == -1 ? Raise((int)b) : -ESRCH,
                Linux.Syscall.Tkill => SendSignal((int)a, (int)b),
                Linux.Syscall.Tgkill => SendSignal((int)b, (int)c, (int)a <= 0 ? -1 : (int)a),
                Linux.Syscall.Uname => Name((byte*)a),
                Linux.Syscall.Fcntl => FileControl((int)a, (int)b, c),
                Linux.Syscall.Flock => Lookup((int)a) is { PathOnly: false } ? 0 : -EBADF,   // advisory locks always succeed in one process
                Linux.Syscall.Fsync or Linux.Syscall.Fdatasync => Flush((int)a),
                Linux.Syscall.Sync => 0,
                Linux.Syscall.Syncfs => Lookup((int)a) is { PathOnly: false } ? 0 : -EBADF,
                Linux.Syscall.Truncate => TruncatePath((nint)a, b),
                Linux.Syscall.Ftruncate => Truncate((int)a, b),
                Linux.Syscall.Fallocate => Allocate((int)a, (int)b, c, d),
                Linux.Syscall.Fadvise64 => Lookup((int)a) is { PathOnly: false } ? 0 : -EBADF,
                Linux.Syscall.Getcwd => CurrentDirectory((byte*)a, b),
                Linux.Syscall.Chdir => ChangeDirectory((nint)a),
                Linux.Syscall.Fchdir => ChangeDirectory((int)a),
                Linux.Syscall.Rename => Rename(AT_FDCWD, (nint)a, AT_FDCWD, (nint)b, 0),
                Linux.Syscall.Renameat => Rename((int)a, (nint)b, (int)c, (nint)d, 0),
                Linux.Syscall.Renameat2 => Rename((int)a, (nint)b, (int)c, (nint)d, (int)e),
                Linux.Syscall.Mkdir => MakeDirectory(AT_FDCWD, (nint)a, (int)b),
                Linux.Syscall.Mkdirat => MakeDirectory((int)a, (nint)b, (int)c),
                Linux.Syscall.Rmdir => Unlink(AT_FDCWD, (nint)a, AT_REMOVEDIR),
                Linux.Syscall.Unlink => Unlink(AT_FDCWD, (nint)a, 0),
                Linux.Syscall.Unlinkat => Unlink((int)a, (nint)b, (int)c),
                Linux.Syscall.Symlink => SymbolicLink((nint)a, AT_FDCWD, (nint)b),
                Linux.Syscall.Symlinkat => SymbolicLink((nint)a, (int)b, (nint)c),
                Linux.Syscall.Readlink => ReadLink(AT_FDCWD, (nint)a, (byte*)b, c),
                Linux.Syscall.Readlinkat => ReadLink((int)a, (nint)b, (byte*)c, d),
                Linux.Syscall.Chmod => ChangeMode(AT_FDCWD, (nint)a, (int)b),
                Linux.Syscall.Fchmod => ChangeMode((int)a, 0, (int)b),
                Linux.Syscall.Fchmodat => ChangeMode((int)a, (nint)b, (int)c),
                Linux.Syscall.Chown => ChangeOwner(AT_FDCWD, (nint)a, (int)b, (int)c, 0),
                Linux.Syscall.Lchown => ChangeOwner(AT_FDCWD, (nint)a, (int)b, (int)c, AT_SYMLINK_NOFOLLOW),
                Linux.Syscall.Fchown => ChangeOwner((int)a, 0, (int)b, (int)c, 0),
                Linux.Syscall.Fchownat => ChangeOwner((int)a, (nint)b, (int)c, (int)d, (int)e),
                Linux.Syscall.Umask => SetFileCreationMask((int)a),
                Linux.Syscall.Gettimeofday => TimeOfDay((long*)a),
                Linux.Syscall.Getrusage => ResourceUsage((int)a, (long*)b),
                Linux.Syscall.Sysinfo => SystemInformation((byte*)a),
                Linux.Syscall.Times => ProcessTimes((long*)a),
                Linux.Syscall.Getuid or Linux.Syscall.Geteuid => UserId,
                Linux.Syscall.Getgid or Linux.Syscall.Getegid => GroupId,
                Linux.Syscall.Setuid => (int)a == UserId ? 0 : -EPERM,
                Linux.Syscall.Setgid => (int)a == GroupId ? 0 : -EPERM,
                Linux.Syscall.Getgroups => Groups((int)a, (uint*)b),
                Linux.Syscall.Getppid => 1,
                Linux.Syscall.Getpgrp or Linux.Syscall.Getpgid or Linux.Syscall.Getsid => Environment.ProcessId,
                Linux.Syscall.Getpriority => 20,                       // nice value 0, offset by 20 as the kernel reports it
                Linux.Syscall.Setpriority => 0,
                Linux.Syscall.RtSigpending => PendingSignals((ulong*)a),
                Linux.Syscall.RtSigtimedwait => -EAGAIN,
                Linux.Syscall.RtSigsuspend => -EINTR,
                Linux.Syscall.Sigaltstack => 0,
                Linux.Syscall.Statfs => FileSystemStatusOf(AT_FDCWD, (nint)a, (FileSystemStatus*)b),
                Linux.Syscall.Fstatfs => FileSystemStatusOf((int)a, 0, (FileSystemStatus*)b),
                Linux.Syscall.Prctl => 0,
                Linux.Syscall.ArchPrctl => a == ARCH_SET_FS ? SetThreadPointer((nint)b) : -EINVAL,
                Linux.Syscall.Setrlimit => ResourceLimit((int)a, (ulong*)b, null),
                Linux.Syscall.Prlimit64 => (int)a is 0 || (int)a == Environment.ProcessId ? ResourceLimit((int)b, (ulong*)c, (ulong*)d) : -ESRCH,
                Linux.Syscall.SetRobustList => SetRobustList((nint)a, b),
                Linux.Syscall.GetRobustList => GetRobustList((int)a, (nint*)b, (long*)c),
                Linux.Syscall.Gettid => CurrentThreadId,
                Linux.Syscall.Time => Time((long*)a),
                Linux.Syscall.Futex => Futex((nint)a, (int)b, (int)c, (Timespec*)d, (nint)e, (int)f),
                Linux.Syscall.SchedGetaffinity => Affinity((byte*)c, b),
                Linux.Syscall.SetThreadArea => SetThreadPointer((nint)a),
                Linux.Syscall.Getdents64 => DirectoryEntries((int)a, (byte*)b, (int)c),
                Linux.Syscall.SetTidAddress => SetTidAddress((nint)a),
                Linux.Syscall.ClockGettime => ClockTime((int)a, (Timespec*)b),
                Linux.Syscall.ClockGetres => ClockResolution((int)a, (Timespec*)b),
                Linux.Syscall.ClockNanosleep => ClockSleep((int)a, (int)b, (Timespec*)c, (Timespec*)d),
                Linux.Syscall.ExitGroup => ExitProcess((int)a),
                Linux.Syscall.Utimes => SetTimes(AT_FDCWD, (nint)a, (long*)b, microseconds: true, 0),
                Linux.Syscall.Utimensat => SetTimes((int)a, (nint)b, (long*)c, microseconds: false, (int)d),
                Linux.Syscall.Openat => Open((int)a, (nint)b, (int)c, (int)d),
                Linux.Syscall.Newfstatat => StatPath((int)a, (nint)b, (nint)c, (int)d),
                Linux.Syscall.Faccessat => Access((int)a, (nint)b, (int)c, 0),
                Linux.Syscall.Faccessat2 => Access((int)a, (nint)b, (int)c, (int)d),
                Linux.Syscall.Getrandom => Random((byte*)a, (ulong)b, (int)c),
                Linux.Syscall.Membarrier => 0,
                _ => -ENOSYS
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception)
        {
            return -Errno(error);
        }
        catch (ThreadInterruptedException)
        {
            // A blocking call that pthread_cancel (SIGCANCEL) interrupted.
            return -EINTR;
        }
    }

    /// <summary>The single mapping from .NET exceptions to Linux errno values.</summary>
    internal static int Errno(Exception error) => error switch
    {
        HostException host => host.Errno,
        FileNotFoundException or DirectoryNotFoundException => ENOENT,
        UnauthorizedAccessException => EACCES,
        PathTooLongException => ENAMETOOLONG,
        ArgumentException => EINVAL,
        NotSupportedException => EINVAL,
        // A Win32Exception (from starting a process) carries the system's own error number: errno on Linux and macOS, a
        // Win32 error code on Windows.
        Win32Exception win32 when OperatingSystem.IsWindows() => FromWin32(win32.NativeErrorCode),
        Win32Exception win32 when OperatingSystem.IsMacOS() => FromDarwin(win32.NativeErrorCode),
        Win32Exception { NativeErrorCode: > 0 and < 4096 } win32 => win32.NativeErrorCode,
        // On Linux the runtime reports the kernel's errno for other I/O failures as the HRESULT itself; macOS numbers the
        // errors it shares with Linux the same way up to ERANGE, except EDEADLK; and Windows reports a Win32 error code in
        // the low half of the HRESULT. The runtime's own exceptions (0x8013xxxx, 0x8007xxxx on Unix) are EIO.
        IOException { HResult: > 0 and < 4096 } io when OperatingSystem.IsLinux() => io.HResult,
        IOException { HResult: > 0 and < 4096 } io when OperatingSystem.IsMacOS() => FromDarwin(io.HResult),
        IOException io when OperatingSystem.IsWindows() && (uint)io.HResult >> 16 == 0x8007 => FromWin32(io.HResult & 0xffff),
        _ => EIO
    };

    internal static int FromDarwin(int error) => error switch
    {
        11 => EDEADLK,
        > 0 and <= ERANGE => error,
        35 => EAGAIN,
        45 or 102 => EOPNOTSUPP,                      // ENOTSUP, EOPNOTSUPP
        60 => ETIMEDOUT,
        62 => ELOOP,
        63 => ENAMETOOLONG,
        66 => ENOTEMPTY,
        78 => ENOSYS,
        _ => EIO
    };

    internal static int FromWin32(int error) => error switch
    {
        2 or 3 => ENOENT,                             // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
        4 => EMFILE,                                  // ERROR_TOO_MANY_OPEN_FILES
        5 or 1920 => EACCES,                          // ERROR_ACCESS_DENIED, ERROR_CANT_ACCESS_FILE
        6 => EBADF,                                   // ERROR_INVALID_HANDLE
        8 or 14 => ENOMEM,                            // ERROR_NOT_ENOUGH_MEMORY, ERROR_OUTOFMEMORY
        17 => EXDEV,                                  // ERROR_NOT_SAME_DEVICE
        19 => EROFS,                                  // ERROR_WRITE_PROTECT
        32 or 33 => EBUSY,                            // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        39 or 112 => ENOSPC,                          // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
        80 or 183 => EEXIST,                          // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
        87 or 123 => EINVAL,                          // ERROR_INVALID_PARAMETER, ERROR_INVALID_NAME
        109 or 232 => EPIPE,                          // ERROR_BROKEN_PIPE, ERROR_NO_DATA
        145 => ENOTEMPTY,                             // ERROR_DIR_NOT_EMPTY
        193 => ENOEXEC,                               // ERROR_BAD_EXE_FORMAT
        206 => ENAMETOOLONG,                          // ERROR_FILENAME_EXCED_RANGE
        267 => ENOTDIR,                               // ERROR_DIRECTORY
        1314 => EPERM,                                // ERROR_PRIVILEGE_NOT_HELD (symbolic links without the privilege)
        1921 => ELOOP,                                // ERROR_CANT_RESOLVE_FILENAME (too many symbolic links)
        _ => EIO
    };

    private static string Text(nint pointer) => pointer == 0 ? throw new ArgumentException("null path") : Marshal.PtrToStringUTF8(pointer)!;

    /// <summary>How a path argument ends, which decides what its last component may be (path_resolution(7)).</summary>
    private enum PathEnd { Name, Slash, Dot, DotDot }

    /// <summary>The most symbolic links one path resolution follows before it fails with ELOOP, as Linux (MAXSYMLINKS).</summary>
    private const int MaxSymbolicLinks = 40;

    /// <summary>
    /// The absolute host path for a path argument relative to a directory descriptor, as the *at calls take it, for a
    /// call that follows a final symbolic link or reads what is there (stat, lstat, open, access, readlink, chdir). A path
    /// ending in "/", "." or ".." names a directory: a final link is followed even for lstat and readlink, the result is
    /// the directory's path, and a file there fails with ENOTDIR.
    /// </summary>
    private static string Resolve(int directory, nint pathPointer)
    {
        string path = ResolveEntry(directory, pathPointer, out PathEnd end);
        return end == PathEnd.Name ? path : DirectoryAt(path);
    }

    /// <summary>
    /// The absolute host path for a path argument, for a call that acts on the last component itself (unlink, rmdir,
    /// rename, mkdir, symlink, open with O_CREAT), and how the argument ends, which each of them checks by its own rule:
    /// a trailing slash is dropped and nothing is followed; a final "." or ".." becomes the directory it names, which must exist.
    /// </summary>
    private static string ResolveEntry(int directory, nint pathPointer, out PathEnd end)
    {
        string path = Text(pathPointer);
        if (path.Length == 0) throw new FileNotFoundException(path);
        if (path.Length >= 4096) throw new PathTooLongException();
        // Windows separates with "\" too, which ends a path as "/" does. Repeated slashes act as one; a UNC path keeps its "//".
        bool windows = OperatingSystem.IsWindows();
        if (windows) path = path.Replace('\\', '/');
        int keep = windows && path.StartsWith("//", StringComparison.Ordinal) ? 2 : 0;
        while (path.IndexOf("//", keep, StringComparison.Ordinal) is int doubled and >= 0) path = path.Remove(doubled, 1);
        end = PathEnd.Name;
        // "C:/" is a drive's root, not "C:" (that drive's current directory) with a slash.
        if (path.Length > 1 && path.EndsWith('/') && !(windows && path.Length == 3 && path[1] == ':'))
        {
            path = path[..^1];
            end = PathEnd.Slash;
        }
        string last = path[(path.LastIndexOf('/') + 1)..];
        if (last == ".") end = PathEnd.Dot;
        else if (last == "..") end = PathEnd.DotDot;
        // The paths the host layer serves itself (/dev, /etc/passwd, /proc/self/exe, zoneinfo) keep their Linux names; a "."
        // or ".." after one of its files is ENOTDIR, and after a directory ("/dev/.") resolves on the host.
        if (HostPaths.IsVirtual(path))
        {
            // /dev/stdout and the like name the program's descriptor: a file or directory it opened by name is that file.
            if (end is PathEnd.Name or PathEnd.Slash && NamedDescriptor(path) is >= 0 and int named && Lookup(named)?.Path is string opened) return opened;
            if (end is PathEnd.Name or PathEnd.Slash) return path;
            if (IsVirtualFile(path[..path.LastIndexOf('/')])) throw new HostException(ENOTDIR);
        }
        path = HostPaths.ToHost(path);
        if (!Path.IsPathRooted(path))
        {
            string start = Directory.GetCurrentDirectory();
            if (directory != AT_FDCWD)
            {
                OpenFile parent = Lookup(directory) ?? throw new HostException(EBADF);
                if (parent.Kind != FileKind.Directory) throw new HostException(ENOTDIR);
                start = parent.Path!;
            }
            path = Path.Combine(start, path);
        }
        // Path.GetFullPath removes "." and ".." textually; the kernel looks up the components before them first.
        return end is PathEnd.Dot or PathEnd.DotDot || HostPaths.Split(path).Components.Contains("..") ? ResolveParents(path, 0) : Path.GetFullPath(path);
    }

    /// <summary>
    /// The directory that a path ending in "/", "." or ".." names, following a final symbolic link: ENOTDIR when a file is
    /// there, and the path the link leads to when nothing is (the caller then fails with ENOENT).
    /// </summary>
    private static string DirectoryAt(string path)
    {
        if (HostPaths.IsVirtual(path)) return IsVirtualFile(path) ? throw new HostException(ENOTDIR) : path;
        string final = FinalPath(path);
        return Directory.Exists(final) || !File.Exists(final) ? final : throw new HostException(ENOTDIR);
    }

    /// <summary>
    /// The path a symbolic link at <paramref name="path"/> leads to, following a chain of links as the kernel does (ELOOP
    /// after <see cref="MaxSymbolicLinks"/>), or the path itself when it is no link; the result may not exist. The host's
    /// own link resolution is not used, because it fails with an error that has no errno for a loop on every host.
    /// </summary>
    private static string FinalPath(string path)
    {
        for (int links = 0; SymbolicLinkAt(path)?.LinkTarget is string linkTarget; links++)
        {
            if (links == MaxSymbolicLinks) throw new HostException(ELOOP);
            string target = HostPaths.ToHost(linkTarget);
            path = Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(path)!, target);
            // A ".." in the target is the parent of what the components before it lead to.
            if (HostPaths.Split(path).Components.Contains("..")) path = ResolveParents(path, links + 1);
        }
        return path;
    }

    /// <summary>
    /// Resolves an absolute path containing "." or ".." as Linux does: each directory component is looked up in order, a
    /// symbolic link among them is followed (its whole chain, and its target's own components) before a later "..", and a
    /// missing or non-directory component is an error. The last component itself is left unresolved unless
    /// <paramref name="followLast"/>, so callers can still treat a final link either way.
    /// </summary>
    private static string ResolveParents(string path, int depth, bool followLast = false)
    {
        if (depth > MaxSymbolicLinks) throw new HostException(ELOOP);
        (string root, string[] components) = HostPaths.Split(path);
        string current = root;
        for (int index = 0; index < components.Length; index++)
        {
            string component = components[index];
            bool last = index == components.Length - 1;
            if (component == ".") continue;
            if (component == "..")
            {
                current = Path.GetDirectoryName(current) ?? root;
                continue;
            }
            string next = Path.Combine(current, component);
            if (last && !followLast) return next;
            if (SymbolicLinkAt(next)?.LinkTarget is string linkTarget)
            {
                string target = HostPaths.ToHost(linkTarget);
                next = ResolveParents(Path.IsPathRooted(target) ? target : Path.Combine(current, target), depth + 1, followLast: true);
            }
            if (last) return next;
            if (!Directory.Exists(next))
            {
                long error = File.Exists(next) ? -ENOTDIR : Missing(next);
                throw new HostException((int)-error);
            }
            current = next;
        }
        return current;
    }

    /// <summary>
    /// The errno for a path the .NET existence checks did not find: the host's own error when it reports one (EACCES for
    /// a path below a directory the process may not search), ENOTDIR when a parent component is not a directory, else ENOENT.
    /// </summary>
    private static long Missing(string path)
    {
        try { File.GetAttributes(path); }
        catch (UnauthorizedAccessException) { return -EACCES; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (IOException error) when (Errno(error) != EIO) { return -Errno(error); }
        for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (File.Exists(parent)) return -ENOTDIR;
            if (Directory.Exists(parent)) break;
        }
        return -ENOENT;
    }

    /// <summary>A failure with a known Linux errno, raised where a helper cannot return -errno itself.</summary>
    private sealed class HostException(int errno) : IOException($"errno {errno}")
    {
        internal int Errno { get; } = errno;
    }
}
