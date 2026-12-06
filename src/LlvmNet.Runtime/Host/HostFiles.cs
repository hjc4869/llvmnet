using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static LlvmNet.Runtime.Linux;

namespace LlvmNet.Runtime;

/// <summary>File descriptors, open file descriptions, pipes, poll and select.</summary>
public static unsafe partial class HostSyscalls
{
    private enum FileKind { Regular, Directory, Pipe, Console, Device }

    /// <summary>An open file description, shared by the descriptors dup makes: offset, status flags and the stream.</summary>
    private sealed class OpenFile(FileKind kind, Stream? stream, string? path, int flags)
    {
        internal readonly FileKind Kind = kind;
        internal readonly Stream? Stream = stream;
        internal readonly string? Path = path;
        internal int Flags = flags;                 // access mode and status flags (O_APPEND, O_NONBLOCK); changed under lock (this)
        internal Pipe? Pipe;                        // FileKind.Pipe: the buffer, and which end this is
        internal bool PipeWriter;
        internal int Console = -1;                  // FileKind.Console: 0, 1 or 2
        internal List<(string Name, byte Type)>? Entries;   // FileKind.Directory: the listing and position, under lock (this)
        internal int EntryIndex;
        internal int References = 1;
        internal bool CanRead => !PathOnly && (Flags & O_ACCMODE) != O_WRONLY;
        internal bool CanWrite => !PathOnly && (Flags & O_ACCMODE) != O_RDONLY;
        // An O_PATH descriptor serves only fstat, fstatfs, fchdir, the *at calls, dup, close and fcntl's descriptor
        // flags; every other call fails on it with EBADF, as on Linux.
        internal bool PathOnly => (Flags & O_PATH) != 0;
        internal bool NonBlocking => (Flags & O_NONBLOCK) != 0;
        internal bool Terminal => Console switch
        {
            0 => !System.Console.IsInputRedirected,
            1 => !System.Console.IsOutputRedirected,
            2 => !System.Console.IsErrorRedirected,
            _ => false
        };
    }

    private sealed record Descriptor(OpenFile File, bool CloseOnExec);

    private static readonly object gate = new();
    private static readonly Dictionary<int, Descriptor> descriptors = new()
    {
        [0] = new(StandardStream(0), false),
        [1] = new(StandardStream(1), false),
        [2] = new(StandardStream(2), false),
    };

    private static OpenFile StandardStream(int number) => new(FileKind.Console, number switch
    {
        0 => Console.OpenStandardInput(),
        1 => Console.OpenStandardOutput(),
        _ => Console.OpenStandardError()
    }, null, number == 0 ? O_RDONLY : O_WRONLY)
    { Console = number };

    private static OpenFile? Lookup(int descriptor)
    {
        lock (gate) return descriptors.GetValueOrDefault(descriptor)?.File;
    }

    /// <summary>
    /// A descriptor's open file, held for the length of one call: a close on another thread removes the descriptor at
    /// once but leaves the stream open until the call ends, as the kernel keeps a file in use by a system call.
    /// </summary>
    private readonly struct FileHold(OpenFile? file) : IDisposable
    {
        internal OpenFile? File => file;

        public void Dispose()
        {
            if (file is null) return;
            bool last;
            lock (gate) last = --file.References == 0;
            if (last && file.Kind != FileKind.Console) file.Stream?.Dispose();
        }
    }

    /// <summary>The open file behind <paramref name="descriptor"/>, or none, held until the result is disposed.</summary>
    private static FileHold Hold(int descriptor)
    {
        lock (gate)
        {
            OpenFile? file = descriptors.GetValueOrDefault(descriptor)?.File;
            if (file is not null) file.References++;
            return new FileHold(file);
        }
    }

    /// <summary>
    /// The lowest free descriptor at or above <paramref name="minimum"/> for one reference to <paramref name="file"/>, or
    /// -EMFILE beyond RLIMIT_NOFILE, which gives the reference up (closing a file no other descriptor holds).
    /// </summary>
    private static int Install(OpenFile file, bool closeOnExec, int minimum = 0)
    {
        ulong limit = SoftLimit(RLIMIT_NOFILE);
        lock (gate)
        {
            int descriptor = minimum;
            while (descriptors.ContainsKey(descriptor)) descriptor++;
            if ((ulong)descriptor < limit)
            {
                descriptors[descriptor] = new Descriptor(file, closeOnExec);
                return descriptor;
            }
        }
        // Outside the table's lock: releasing a pipe end wakes poll, which looks descriptors up under its own lock.
        Release(file);
        return -EMFILE;
    }

    private static OpenFile Retain(OpenFile file)
    {
        lock (gate) file.References++;
        file.Pipe?.Retain(file.PipeWriter);
        return file;
    }

    private static void Release(OpenFile file)
    {
        bool last;
        lock (gate) last = --file.References == 0;
        file.Pipe?.Release(file.PipeWriter);
        if (last && file.Kind != FileKind.Console) file.Stream?.Dispose();
    }

    /// <summary>
    /// Taken around every O_APPEND write to a regular file, so that finding the end and writing there is one step for all
    /// the process's descriptors of the file, as Linux makes it; .NET has no append mode that the host's kernel keeps.
    /// </summary>
    private static readonly object appendGate = new();

    // A seekable stream is locked for each read and write, because threads sharing a descriptor share its offset, which
    // FileStream keeps in an unsynchronized field; pipes, terminals and other unseekable streams are left unlocked.
    // The RWF_* flags of preadv2 and pwritev2 (no other caller passes any): RWF_NOWAIT makes a pipe transfer non-blocking,
    // RWF_APPEND writes at the end, RWF_DSYNC and RWF_SYNC write through to the disk; RWF_HIPRI has no effect.
    private static long Read(int descriptor, nint buffer, long count, int flags = 0)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || !file.CanRead) return -EBADF;
        if (file.Kind == FileKind.Directory) return -EISDIR;
        if (count < 0) return -EINVAL;
        var target = new Span<byte>((void*)buffer, (int)Math.Min(count, int.MaxValue));
        if (file.Pipe is Pipe pipe) return pipe.Read(target, file.NonBlocking || (flags & RWF_NOWAIT) != 0);
        Stream stream = file.Stream!;
        if (!stream.CanSeek) return stream.Read(target);
        lock (stream) return stream.Read(target);
    }

    private static long Write(int descriptor, nint buffer, long count, int flags = 0)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || !file.CanWrite) return -EBADF;
        if (count < 0) return -EINVAL;
        var source = new ReadOnlySpan<byte>((void*)buffer, (int)Math.Min(count, int.MaxValue));
        if (file.Pipe is Pipe pipe)
        {
            long written = pipe.Write(source, file.NonBlocking || (flags & RWF_NOWAIT) != 0);
            if (written == -EPIPE) Raise(SIGPIPE);
            return written;
        }
        Stream stream = file.Stream!;
        if (!stream.CanSeek)
        {
            stream.Write(source);
            if (file.Kind == FileKind.Console) stream.Flush();
            return source.Length;
        }
        lock (stream)
        {
            if ((file.Flags & O_APPEND) == 0 && (flags & RWF_APPEND) == 0) stream.Write(source);
            else
                lock (appendGate)
                {
                    stream.Seek(0, SeekOrigin.End);
                    stream.Write(source);
                }
            if ((flags & (RWF_DSYNC | RWF_SYNC)) != 0 && stream is FileStream synchronized) synchronized.Flush(true);
        }
        return source.Length;
    }

    /// <summary>pread64: regular files only; the descriptor's offset is not changed.</summary>
    private static long ReadAt(int descriptor, nint buffer, long count, long offset)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || !file.CanRead) return -EBADF;
        if (file.Kind == FileKind.Directory) return -EISDIR;
        // Character devices (/dev/null, /dev/zero, /dev/urandom) take an offset and ignore it.
        if (file.Kind == FileKind.Device) return offset < 0 || count < 0 ? -EINVAL : Read(descriptor, buffer, count);
        if (file.Stream is not { CanSeek: true } stream) return -ESPIPE;
        if (offset < 0 || count < 0) return -EINVAL;
        var target = new Span<byte>((void*)buffer, (int)Math.Min(count, int.MaxValue));
        if (stream is FileStream fileStream) return RandomAccess.Read(fileStream.SafeFileHandle, target, offset);
        lock (stream)
        {
            long position = stream.Position;
            stream.Position = offset;
            int done = stream.Read(target);
            stream.Position = position;
            return done;
        }
    }

    /// <summary>pwrite64: as Linux, a descriptor opened with O_APPEND appends whatever the offset.</summary>
    private static long WriteAt(int descriptor, nint buffer, long count, long offset, int flags = 0)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || !file.CanWrite) return -EBADF;
        if (file.Kind == FileKind.Device) return offset < 0 || count < 0 ? -EINVAL : Write(descriptor, buffer, count);
        if (file.Stream is not FileStream stream) return file.Pipe is not null || file.Kind == FileKind.Console ? -ESPIPE : -EINVAL;
        if (offset < 0 || count < 0) return -EINVAL;
        var source = new ReadOnlySpan<byte>((void*)buffer, (int)Math.Min(count, int.MaxValue));
        SafeFileHandle handle = stream.SafeFileHandle;
        if ((file.Flags & O_APPEND) == 0 && (flags & RWF_APPEND) == 0) RandomAccess.Write(handle, source, offset);
        else lock (appendGate) RandomAccess.Write(handle, source, RandomAccess.GetLength(handle));
        if ((flags & (RWF_DSYNC | RWF_SYNC)) != 0) RandomAccess.FlushToDisk(handle);
        return source.Length;
    }

    /// <summary>
    /// sendfile and copy_file_range (<paramref name="fileRange"/>): copies from a regular file through a buffer, from its
    /// position or from *inputOffset (which then advances instead), to the output's position or *outputOffset, at most
    /// 0x7ffff000 bytes per call as in Linux. An input read from its position moves on by what was written, not read.
    /// </summary>
    private static long CopyRange(int input, nint inputOffset, int output, nint outputOffset, long count, bool fileRange)
    {
        OpenFile? source = Lookup(input), destination = Lookup(output);
        if (source is null || !source.CanRead || destination is null || !destination.CanWrite) return -EBADF;
        // copy_file_range refuses an O_APPEND output with EBADF, sendfile with EINVAL.
        if ((destination.Flags & O_APPEND) != 0) return fileRange ? -EBADF : -EINVAL;
        if (source.Kind != FileKind.Regular || count < 0) return -EINVAL;
        if (outputOffset != 0 && destination.Kind != FileKind.Regular) return -EINVAL;
        if (inputOffset != 0 && *(long*)inputOffset < 0 || outputOffset != 0 && *(long*)outputOffset < 0) return -EINVAL;
        // copy_file_range within one file refuses overlapping ranges.
        if (fileRange && source.Path is not null && destination.Path is not null && SameFile(source.Path, destination.Path))
        {
            long from = inputOffset != 0 ? *(long*)inputOffset : Seek(input, 0, SEEK_CUR);
            long to = outputOffset != 0 ? *(long*)outputOffset : Seek(output, 0, SEEK_CUR);
            if (from < to + count && to < from + count) return -EINVAL;
        }
        count = Math.Min(count, 0x7ffff000);
        const int size = 65536;
        byte* buffer = (byte*)NativeMemory.Alloc(size);
        long total = 0;
        try
        {
            while (total < count)
            {
                long chunk = Math.Min(size, count - total);
                long read = inputOffset != 0 ? ReadAt(input, (nint)buffer, chunk, *(long*)inputOffset + total) : Read(input, (nint)buffer, chunk);
                if (read <= 0)
                {
                    if (total == 0 && read < 0) return read;
                    break;
                }
                long written = outputOffset != 0 ? WriteAt(output, (nint)buffer, read, *(long*)outputOffset + total) : Write(output, (nint)buffer, read);
                // Bytes read but not written go back to the input, as they were never taken from it.
                if (inputOffset == 0 && written < read) Seek(input, -(read - Math.Max(written, 0)), SEEK_CUR);
                if (written <= 0)
                {
                    if (total == 0) return written;
                    break;
                }
                total += written;
                if (read < chunk || written < read) break;
            }
        }
        finally { NativeMemory.Free(buffer); }
        if (inputOffset != 0) *(long*)inputOffset += total;
        if (outputOffset != 0) *(long*)outputOffset += total;
        return total;
    }

    /// <summary>The most bytes a vectored transfer gathers into one host write or scatters from one host read.</summary>
    private const int GatherLimit = 65536;

    /// <summary>
    /// readv, writev, preadv and pwritev. As in Linux, the vectors make one transfer: up to <see cref="GatherLimit"/>
    /// bytes in all go through one buffer and one host call, so a pipe write of at most PIPE_BUF bytes stays atomic, a
    /// read from a pipe or terminal returns what is there instead of waiting to fill the later vectors, and musl's
    /// stdio, which writes its buffer and the new data together and reads into the caller's buffer and its own, makes
    /// one host call per flush or refill as natively. Longer transfers go in runs of vectors that fit the buffer (a
    /// longer vector alone) and end at the first short count; reads go past the first run only from regular files and
    /// devices, which never block. <paramref name="offset"/> is null for readv and writev (and preadv2 and pwritev2 at
    /// offset -1), which use the descriptor's offset; <paramref name="flags"/> are those of preadv2 and pwritev2.
    /// </summary>
    private static long Vector(int descriptor, nint vectors, int count, bool read, long? offset, int flags = 0)
    {
        if (count is < 0 or > 1024) return -EINVAL;
        var vector = (IoVector*)vectors;
        long sum = 0;
        for (int index = 0; index < count; index++)
            if (vector[index].Length < 0 || (sum += vector[index].Length) < 0) return -EINVAL;
        if ((flags & ~(RWF_HIPRI | RWF_DSYNC | RWF_SYNC | RWF_NOWAIT | RWF_APPEND)) != 0) return Lookup(descriptor) is null ? -EBADF : -EOPNOTSUPP;
        // As the kernel's, a positional transfer may not run past the largest file offset.
        if (offset > long.MaxValue - sum) return Lookup(descriptor) is null ? -EBADF : -EINVAL;
        if (sum == 0) return Transfer(descriptor, 0, 0, read, offset, flags);
        long total = 0;
        for (int first = 0, end; first < count; first = end)
        {
            long length = vector[first].Length;
            int filled = length > 0 ? 1 : 0, last = first;
            for (end = first + 1; end < count && length + vector[end].Length <= GatherLimit; end++)
                if (vector[end].Length > 0) (length, filled, last) = (length + vector[end].Length, filled + 1, end);
            if (length == 0) continue;
            long? at = offset + total;
            long done = filled == 1 ? Transfer(descriptor, vector[last].Base, length, read, at, flags)
                : Gathered(descriptor, vector + first, end - first, (int)length, read, at, flags);
            if (done < 0) return total > 0 ? total : done;
            total += done;
            if (done < length || read && Lookup(descriptor)?.Kind is not (FileKind.Regular or FileKind.Device)) break;
        }
        return total;
    }

    /// <summary>One host call for <paramref name="count"/> vectors of <paramref name="length"/> bytes in all, through a pooled buffer.</summary>
    private static long Gathered(int descriptor, IoVector* vector, int count, int length, bool read, long? offset, int flags)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            fixed (byte* start = buffer)
            {
                byte* next = start;
                if (!read)
                    for (int index = 0; index < count; next += vector[index++].Length)
                        NativeMemory.Copy((void*)vector[index].Base, next, (nuint)vector[index].Length);
                long done = Transfer(descriptor, (nint)start, length, read, offset, flags);
                for (long left = read ? done : 0, index = 0; left > 0; index++)
                {
                    long part = Math.Min(left, vector[index].Length);
                    NativeMemory.Copy(next, (void*)vector[index].Base, (nuint)part);
                    next += part;
                    left -= part;
                }
                return done;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>read or write at the descriptor's offset, or pread or pwrite at <paramref name="offset"/> when there is one.</summary>
    private static long Transfer(int descriptor, nint buffer, long count, bool read, long? offset, int flags) => offset is not long at
        ? read ? Read(descriptor, buffer, count, flags) : Write(descriptor, buffer, count, flags)
        : read ? ReadAt(descriptor, buffer, count, at) : WriteAt(descriptor, buffer, count, at, flags);

    private static long Seek(int descriptor, long offset, int whence)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || file.PathOnly) return -EBADF;
        if (file.Kind == FileKind.Directory)
        {
            // Directory offsets are entry positions, as getdents64 reports them in d_off (rewinddir, seekdir, telldir).
            lock (file)
            {
                long entry = whence switch { SEEK_SET => offset, SEEK_CUR => file.EntryIndex + offset, _ => -1 };
                if (entry < 0) return -EINVAL;
                if (entry == 0) file.Entries = null;
                file.EntryIndex = (int)Math.Min(entry, int.MaxValue);
                return entry;
            }
        }
        using FileStream? redirected = RedirectedFile(file);
        if ((redirected ?? file.Stream) is not { CanSeek: true } stream) return -ESPIPE;
        lock (stream)
        {
            long length = stream.Length;
            // SEEK_DATA and SEEK_HOLE fail with ENXIO outside the file; every host file is data up to its one hole at the end.
            if (whence is SEEK_DATA or SEEK_HOLE && (offset < 0 || offset >= length)) return -ENXIO;
            long position = whence switch
            {
                SEEK_SET => offset,
                SEEK_CUR => stream.Position + offset,
                SEEK_END => length + offset,
                SEEK_DATA => offset,
                SEEK_HOLE => length,
                _ => -1
            };
            if (position < 0) return -EINVAL;
            position = stream.Seek(position, SeekOrigin.Begin);
            // FileStream keeps its own offset; reading SafeFileHandle moves the descriptor's (lseek), as reads use it.
            if (redirected is not null) _ = redirected.SafeFileHandle;
            return position;
        }
    }

    /// <summary>
    /// A standard stream the shell redirected from or to a regular file, as a FileStream over the descriptor, or null.
    /// Reads and writes stay on the console stream, whose read(2) and write(2) move the descriptor's offset as natively
    /// (other commands of the shell share it); the FileStream, created per call from that offset, only seeks and sizes
    /// it. Windows standard handles are not descriptors 0 to 2, so there they stay streams.
    /// </summary>
    private static FileStream? RedirectedFile(OpenFile file)
    {
        if (file.Kind != FileKind.Console || file.Terminal || OperatingSystem.IsWindows()) return null;
        try
        {
            var stream = new FileStream(new SafeFileHandle(file.Console, false), file.Console == 0 ? FileAccess.Read : FileAccess.Write, 0);
            if (stream.CanSeek) return stream;
            stream.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    private static long Close(int descriptor)
    {
        Descriptor? closed;
        lock (gate)
            if (!descriptors.Remove(descriptor, out closed)) return -EBADF;
        Release(closed.File);
        return 0;
    }

    /// <summary>dup (<paramref name="target"/> null: the lowest free descriptor), dup2 and dup3 (that descriptor, closed first if open).</summary>
    private static long Duplicate(int descriptor, int? target, int flags)
    {
        if ((flags & ~O_CLOEXEC) != 0) return -EINVAL;
        OpenFile? replaced = null;
        int result;
        lock (gate)
        {
            // The kernel takes the new descriptor as unsigned, so a negative one is beyond RLIMIT_NOFILE: EBADF.
            ulong limit = SoftLimit(RLIMIT_NOFILE);
            if (target is int fixedTarget && (ulong)(uint)fixedTarget >= limit) return -EBADF;
            if (!descriptors.TryGetValue(descriptor, out Descriptor? source)) return -EBADF;
            if (target is not int chosen)
            {
                chosen = 0;
                while (descriptors.ContainsKey(chosen)) chosen++;
                if ((ulong)chosen >= limit) return -EMFILE;
            }
            if (descriptors.Remove(chosen, out Descriptor? old)) replaced = old.File;
            Retain(source.File);
            descriptors[chosen] = new Descriptor(source.File, (flags & O_CLOEXEC) != 0);
            result = chosen;
        }
        if (replaced is not null) Release(replaced);
        return result;
    }

    private static long FileControl(int descriptor, int command, long argument)
    {
        Descriptor? entry;
        lock (gate) entry = descriptors.GetValueOrDefault(descriptor);
        if (entry is null) return -EBADF;
        OpenFile file = entry.File;
        if (file.PathOnly && command is not (F_DUPFD or F_DUPFD_CLOEXEC or F_GETFD or F_SETFD or F_GETFL)) return -EBADF;
        switch (command)
        {
            case F_DUPFD or F_DUPFD_CLOEXEC:
                // The kernel takes the lowest descriptor as an int and refuses one at or past RLIMIT_NOFILE.
                int lowest = (int)argument;
                if ((uint)lowest >= SoftLimit(RLIMIT_NOFILE)) return -EINVAL;
                return Install(Retain(file), command == F_DUPFD_CLOEXEC, lowest);
            case F_GETFD:
                return entry.CloseOnExec ? FD_CLOEXEC : 0;
            case F_SETFD:
                // Whatever the descriptor names now: another thread may have closed or replaced it since the lookup.
                lock (gate)
                {
                    if (descriptors.GetValueOrDefault(descriptor) is not Descriptor current) return -EBADF;
                    descriptors[descriptor] = current with { CloseOnExec = (argument & FD_CLOEXEC) != 0 };
                }
                return 0;
            case F_GETFL:
                return file.Flags & ~O_CLOEXEC;
            case F_SETFL:
                const int changeable = O_APPEND | O_NONBLOCK;
                lock (file) file.Flags = file.Flags & ~changeable | (int)argument & changeable;
                return 0;
            case F_GETLK or F_OFD_GETLK:
                *(short*)argument = F_UNLCK;                         // struct flock l_type: one process holds every lock
                return 0;
            case F_SETLK or F_SETLKW or F_OFD_SETLK or F_OFD_SETLKW:
                return 0;
            case F_GETPIPE_SZ or F_SETPIPE_SZ:
                return file.Pipe is null ? -EBADF : Pipe.Capacity;
            default:
                return -EINVAL;
        }
    }

    private static long Flush(int descriptor)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || file.PathOnly) return -EBADF;
        if (file.Stream is FileStream stream) stream.Flush(true);
        else if (file.Kind is FileKind.Pipe or FileKind.Console) return -EINVAL;
        return 0;
    }

    private static long Truncate(int descriptor, long length)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || file.PathOnly) return -EBADF;
        if (file.Stream is not FileStream stream || !file.CanWrite || length < 0) return -EINVAL;
        lock (stream)
        {
            long position = stream.Position;
            stream.SetLength(length);
            stream.Position = position;
        }
        return 0;
    }

    /// <summary>fallocate mode 0: makes the file at least offset + length bytes long.</summary>
    private static long Allocate(int descriptor, int mode, long offset, long length)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || !file.CanWrite) return -EBADF;
        if (file.Stream is not FileStream stream) return -ENODEV;
        if (mode != 0) return -EOPNOTSUPP;
        if (offset < 0 || length <= 0) return -EINVAL;
        if (offset > long.MaxValue - length) return -EFBIG;
        lock (stream)
            if (stream.Length < offset + length)
            {
                // FileStream moves a position past the new end back to it; the descriptor's offset stays where it was.
                long position = stream.Position;
                stream.SetLength(offset + length);
                stream.Position = position;
            }
        return 0;
    }

    private static long Control(int descriptor, long request, nint argument)
    {
        using FileHold held = Hold(descriptor);
        OpenFile? file = held.File;
        if (file is null || file.PathOnly) return -EBADF;
        switch (request)
        {
            case TIOCGWINSZ:
                if (!file.Terminal) return -ENOTTY;
                ushort* size = (ushort*)argument;
                size[0] = (ushort)Math.Max(1, ConsoleSize(() => Console.WindowHeight, 24));
                size[1] = (ushort)Math.Max(1, ConsoleSize(() => Console.WindowWidth, 80));
                size[2] = size[3] = 0;
                return 0;
            case TCGETS:
                if (!file.Terminal) return -ENOTTY;
                // struct termios for a cooked terminal: ICRNL | IXON, OPOST | ONLCR, B38400 | CS8 | CREAD, ISIG | ICANON | ECHO...
                new Span<byte>((void*)argument, 60).Clear();
                uint* modes = (uint*)argument;
                modes[0] = 0x500; modes[1] = 0x5; modes[2] = 0xbf; modes[3] = 0x8a3b;
                byte* characters = (byte*)argument + 17;
                characters[0] = 3; characters[1] = 28; characters[2] = 127; characters[3] = 21; characters[4] = 4; characters[6] = 1;
                return 0;
            case TCSETS or TCSETSW or TCSETSF:
                return file.Terminal ? 0 : -ENOTTY;
            case FIONREAD:
                *(int*)argument = file.Pipe is Pipe pipe ? pipe.Available
                    : file.Stream is { CanSeek: true } stream ? (int)Math.Clamp(stream.Length - stream.Position, 0, int.MaxValue) : 0;
                return 0;
            case FIONBIO:
                bool nonBlocking = *(int*)argument != 0;
                lock (file) file.Flags = nonBlocking ? file.Flags | O_NONBLOCK : file.Flags & ~O_NONBLOCK;
                return 0;
            default:
                return -ENOTTY;
        }

        static int ConsoleSize(Func<int> read, int fallback)
        {
            try { return read(); }
            catch (Exception error) when (error is IOException or PlatformNotSupportedException) { return fallback; }
        }
    }

    private static long Open(int directory, nint pathPointer, int flags, int mode)
    {
        bool create = (flags & O_CREAT) != 0, exclusive = (flags & O_EXCL) != 0, truncate = (flags & O_TRUNC) != 0;
        int access = flags & O_ACCMODE;
        // O_TMPFILE (an unnamed file in a directory) is not provided; its bit without O_DIRECTORY is EINVAL, as on Linux.
        if ((flags & __O_TMPFILE) != 0) return (flags & O_TMPFILE) != O_TMPFILE ? -EINVAL : -EOPNOTSUPP;
        string path = ResolveEntry(directory, pathPointer, out PathEnd end);
        if (end != PathEnd.Name)
        {
            // O_CREAT makes a file, which a path ending in "/", "." or ".." cannot name; other opens need a directory there.
            if (create) return -EISDIR;
            path = DirectoryAt(path);
        }
        bool closeOnExec = (flags & O_CLOEXEC) != 0;
        if (VirtualFile(path) is (uint virtualMode, _))
        {
            if (create && exclusive) return -EEXIST;
            if ((flags & O_DIRECTORY) != 0) return -ENOTDIR;
            // The identity files and time zones are read-only (0444), as the real ones are to an unprivileged user.
            if ((virtualMode & 0x80) == 0 && (access != O_RDONLY || truncate)) return -EACCES;
        }
        if (OpenDevice(path, flags) is OpenFile device) return Install(device, closeOnExec);
        if (HostPaths.IsExecutableLink(path) && (flags & O_NOFOLLOW) == 0 && ProcessRuntime.Executable is string executable) path = executable;
        if (SymbolicLinkAt(path) is not null)
        {
            if (create && exclusive) return -EEXIST;
            // O_NOFOLLOW refuses a final link, except that O_PATH opens the link itself.
            if ((flags & O_NOFOLLOW) != 0)
                return (flags & O_PATH) == 0 ? -ELOOP : (flags & O_DIRECTORY) != 0 ? -ENOTDIR : Install(new OpenFile(FileKind.Regular, null, path, flags), closeOnExec);
            // Everything below looks at what the link leads to (a file it creates, ELOOP for a loop).
            path = FinalPath(path);
        }
        if (Directory.Exists(path))
        {
            if (create && exclusive) return -EEXIST;
            if (access != O_RDONLY || create || truncate) return -EISDIR;
            // A directory the process may not read fails at open, as opendir does natively, not at the first read.
            if ((flags & O_PATH) == 0)
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) entries.MoveNext();
            return Install(new OpenFile(FileKind.Directory, null, path, flags), closeOnExec);
        }
        bool exists = File.Exists(path);
        if ((flags & O_DIRECTORY) != 0) return exists ? -ENOTDIR : Missing(path);
        if (exists && create && exclusive) return -EEXIST;
        if (!exists && (!create || !Directory.Exists(Path.GetDirectoryName(path)))) return Missing(path);
        if ((flags & O_PATH) != 0) return Install(new OpenFile(FileKind.Regular, null, path, flags), closeOnExec);
        var options = new FileStreamOptions
        {
            Mode = create ? exclusive ? FileMode.CreateNew : truncate ? FileMode.Create : FileMode.OpenOrCreate : truncate ? FileMode.Truncate : FileMode.Open,
            Access = access switch { O_RDONLY => FileAccess.Read, O_WRONLY => FileAccess.Write, _ => FileAccess.ReadWrite },
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0
        };
        // .NET refuses to create or truncate a file it opens only for reading; POSIX allows it, so open the stream for
        // reading and writing. The descriptor still reads only: OpenFile checks reads and writes against flags.
        if (options.Access == FileAccess.Read && options.Mode is FileMode.Create or FileMode.CreateNew or FileMode.Truncate) options.Access = FileAccess.ReadWrite;
        if (create && !OperatingSystem.IsWindows()) options.UnixCreateMode = CreationMode(mode);
        var stream = new FileStream(path, options);
        if (!OperatingSystem.IsWindows() && !exists && options.UnixCreateMode is UnixFileMode created && HostUmaskCut(created))
            File.SetUnixFileMode(stream.SafeFileHandle, created);
        return Install(new OpenFile(FileKind.Regular, stream, path, flags & ~O_CREAT & ~O_EXCL & ~O_TRUNC), closeOnExec);
    }

    /// <summary>
    /// Paths every host provides itself: random sources, null, zero, the standard streams, the synthetic identity files and,
    /// where the host has no zoneinfo, generated TZif images.
    /// </summary>
    private static OpenFile? OpenDevice(string path, int flags)
    {
        Stream? stream = path switch
        {
            "/dev/urandom" or "/dev/random" => new RandomStream(),
            "/dev/null" => Stream.Null,
            "/dev/zero" => new ZeroStream(),
            "/etc/passwd" => new MemoryStream(Encoding.UTF8.GetBytes(PasswordFile()), writable: false),
            "/etc/group" => new MemoryStream(Encoding.UTF8.GetBytes(GroupFile()), writable: false),
            _ when HostZoneInfo.Image(path) is byte[] zone => new MemoryStream(zone, writable: false),
            _ => null
        };
        if (stream is not null) return new OpenFile(stream is MemoryStream ? FileKind.Regular : FileKind.Device, stream, null, flags);
        if (path == "/dev/tty")
            return (flags & O_ACCMODE) switch
            {
                O_RDONLY => StandardStream(0),
                O_WRONLY => StandardStream(1),
                _ => new OpenFile(FileKind.Console, new TerminalStream(), null, O_RDWR) { Console = Console.IsInputRedirected ? 1 : 0 }
            };
        // A named descriptor that is no file by name (ResolveEntry gave its path): a terminal opens anew; a pipe or device
        // is shared, as reopening it through /proc/self/fd reaches the same pipe or device.
        int named = NamedDescriptor(path);
        if (named < 0) return null;
        OpenFile file = RetainDescriptor(named) ?? throw new HostException(ENOENT);
        if (file.Kind != FileKind.Console) return file;
        Release(file);
        return StandardStream(file.Console);
    }

    /// <summary>The descriptor /dev/stdin, /dev/stdout, /dev/stderr or /dev/fd/N names (Linux links them to /proc/self/fd/N), or -1.</summary>
    private static int NamedDescriptor(string path) => path switch
    {
        "/dev/stdin" => 0,
        "/dev/stdout" => 1,
        "/dev/stderr" => 2,
        _ when path.StartsWith("/dev/fd/", StringComparison.Ordinal) &&
            int.TryParse(path.AsSpan(8), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) => number,
        _ => -1
    };

    /// <summary>A reference to a descriptor's open file, taken in one step with the lookup so a close on another thread cannot come between; null when it is not open.</summary>
    private static OpenFile? RetainDescriptor(int descriptor)
    {
        OpenFile? file;
        lock (gate)
        {
            file = descriptors.GetValueOrDefault(descriptor)?.File;
            if (file is null) return null;
            file.References++;
        }
        file.Pipe?.Retain(file.PipeWriter);
        return file;
    }

    /// <summary>/dev/tty opened for reading and writing: reads come from standard input and writes go to standard output.</summary>
    private sealed class TerminalStream : Stream
    {
        private readonly Stream input = Console.OpenStandardInput(), output = Console.OpenStandardOutput();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => input.Read(buffer);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => output.Write(buffer);
        public override void Flush() => output.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class RandomStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override int Read(byte[] buffer, int offset, int count) { HostRandom.Fill(buffer.AsSpan(offset, count)); return count; }
        public override int Read(Span<byte> buffer) { HostRandom.Fill(buffer); return buffer.Length; }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ZeroStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override int Read(byte[] buffer, int offset, int count) { buffer.AsSpan(offset, count).Clear(); return count; }
        public override int Read(Span<byte> buffer) { buffer.Clear(); return buffer.Length; }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// An in-process pipe with Linux semantics: 64 KiB of buffer, blocking or O_NONBLOCK ends, end of file once every
    /// write end is closed, EPIPE (and SIGPIPE) for writes without a reader, and atomic writes up to PIPE_BUF bytes.
    /// </summary>
    private sealed class Pipe
    {
        internal const int Capacity = 65536;
        private const int AtomicWrite = 4096;
        private readonly byte[] buffer = new byte[Capacity];
        private int start, count, readers = 1, writers = 1;

        internal int Available { get { lock (this) return count; } }

        internal short Readiness(bool writer)
        {
            lock (this)
            {
                if (writer) return (short)((readers == 0 ? POLLERR : 0) | (count < Capacity ? POLLOUT | POLLWRNORM : 0));
                return (short)((count > 0 ? POLLIN | POLLRDNORM : 0) | (writers == 0 ? POLLHUP : 0));
            }
        }

        internal void Retain(bool writer)
        {
            lock (this) { if (writer) writers++; else readers++; }
        }

        internal void Release(bool writer)
        {
            lock (this)
            {
                if (writer) writers--; else readers--;
                Monitor.PulseAll(this);
            }
            SignalIo();
        }

        internal long Read(Span<byte> target, bool nonBlocking)
        {
            if (target.IsEmpty) return 0;
            int done;
            lock (this)
            {
                while (count == 0)
                {
                    if (writers == 0) return 0;
                    if (nonBlocking) return -EAGAIN;
                    Monitor.Wait(this);
                }
                done = Math.Min(target.Length, count);
                int first = Math.Min(done, Capacity - start);
                buffer.AsSpan(start, first).CopyTo(target);
                buffer.AsSpan(0, done - first).CopyTo(target[first..]);
                start = (start + done) % Capacity;
                count -= done;
                Monitor.PulseAll(this);
            }
            SignalIo();
            return done;
        }

        /// <summary>
        /// Writes all of <paramref name="source"/>, blocking while the buffer is full. Before it blocks, the bytes it
        /// already wrote are announced to poll and select (outside the pipe's lock, which they take inside theirs), so a
        /// reader waiting there drains the pipe; and a wait interrupted after a partial write returns the count, as Linux
        /// does for a write a signal interrupts.
        /// </summary>
        internal long Write(ReadOnlySpan<byte> source, bool nonBlocking)
        {
            int written = 0;
            while (true)
            {
                int announced = written;
                long result = 0;                            // 0 while the write goes on, else what it returns
                bool full = false;
                lock (this)
                {
                    while (written < source.Length)
                    {
                        if (readers == 0) { result = written > 0 ? written : -EPIPE; break; }
                        int space = Capacity - count, wanted = source.Length - written;
                        if (space == 0 || source.Length <= AtomicWrite && space < wanted)
                        {
                            if (nonBlocking) { result = written > 0 ? written : -EAGAIN; break; }
                            if (written > announced) { full = true; break; }
                            try { Monitor.Wait(this); }
                            catch (ThreadInterruptedException) when (written > 0) { return written; }
                            continue;
                        }
                        int chunk = Math.Min(space, wanted), end = (start + count) % Capacity, first = Math.Min(chunk, Capacity - end);
                        source.Slice(written, first).CopyTo(buffer.AsSpan(end));
                        source.Slice(written + first, chunk - first).CopyTo(buffer);
                        count += chunk;
                        written += chunk;
                        Monitor.PulseAll(this);
                    }
                }
                // poll and select lock a pipe inside their own lock, so the pipe's lock is not held here.
                if (written > announced) SignalIo();
                if (!full) return result != 0 ? result : written;
            }
        }
    }

    private static long CreatePipe(int* ends, int flags)
    {
        if ((flags & ~(O_CLOEXEC | O_NONBLOCK)) != 0) return -EINVAL;
        var pipe = new Pipe();
        int status = flags & O_NONBLOCK;
        bool closeOnExec = (flags & O_CLOEXEC) != 0;
        int reader = Install(new OpenFile(FileKind.Pipe, null, null, O_RDONLY | status) { Pipe = pipe }, closeOnExec);
        if (reader < 0) return reader;
        int writer = Install(new OpenFile(FileKind.Pipe, null, null, O_WRONLY | status) { Pipe = pipe, PipeWriter = true }, closeOnExec);
        if (writer < 0) { Close(reader); return writer; }
        (ends[0], ends[1]) = (reader, writer);
        return 0;
    }

    /// <summary>Pulsed whenever a pipe changes state, so poll and select can wait for readiness.</summary>
    private static readonly object ioChanged = new();

    /// <summary>The poll and select calls between counting themselves and returning, so a pipe operation with none
    /// skips <see cref="ioChanged"/>.</summary>
    private static int ioWaiters;

    /// <summary>
    /// Wakes poll and select after a pipe changed state, which it does under the pipe's lock. A waiter counts itself
    /// before it takes that lock to read the pipe's state, so it either reads the change or is counted by the time
    /// this runs after the change, and then waits on <see cref="ioChanged"/> before this can take it.
    /// </summary>
    private static void SignalIo()
    {
        if (Volatile.Read(ref ioWaiters) != 0)
            lock (ioChanged) Monitor.PulseAll(ioChanged);
    }

    /// <summary>Readiness of one descriptor: pipes report their state; files, devices and the console are always ready.</summary>
    private static short Readiness(int descriptor, short events)
    {
        if (descriptor < 0) return 0;
        OpenFile? file = Lookup(descriptor);
        if (file is null) return POLLNVAL;
        short ready = file.Pipe is Pipe pipe ? pipe.Readiness(file.PipeWriter)
            : (short)((file.CanRead ? POLLIN | POLLRDNORM : 0) | (file.CanWrite ? POLLOUT | POLLWRNORM : 0));
        return (short)(ready & (events | POLLERR | POLLHUP | POLLNVAL));
    }

    private static long Poll(PollDescriptor* entries, int count, int timeout)
    {
        if (count < 0 || count > 1 << 20 || timeout == InvalidTimeout) return -EINVAL;
        long deadline = timeout < 0 ? long.MaxValue : Stopwatch.GetTimestamp() + timeout * Stopwatch.Frequency / 1000;
        lock (ioChanged)
        {
            Interlocked.Increment(ref ioWaiters);
            try
            {
                while (true)
                {
                    int ready = 0;
                    for (int index = 0; index < count; index++)
                        if ((entries[index].ReturnedEvents = Readiness(entries[index].Descriptor, entries[index].Events)) != 0) ready++;
                    if (ready > 0 || timeout == 0) return ready;
                    if (!WaitForIo(deadline)) return 0;
                }
            }
            finally { Interlocked.Decrement(ref ioWaiters); }
        }
    }

    private static long Select(int count, ulong* read, ulong* write, ulong* exceptional, int timeout)
    {
        if (count is < 0 or > 1024 || timeout == InvalidTimeout) return -EINVAL;
        int words = (count + 63) / 64;
        Span<ulong> wanted = stackalloc ulong[words], canRead = stackalloc ulong[words], canWrite = stackalloc ulong[words];
        for (int word = 0; word < words; word++)
        {
            ulong inRange = count - word * 64 >= 64 ? ulong.MaxValue : (1UL << (count - word * 64)) - 1;
            wanted[word] = ((read == null ? 0 : read[word]) | (write == null ? 0 : write[word]) | (exceptional == null ? 0 : exceptional[word])) & inRange;
        }
        // Linux checks every descriptor in the sets before it waits and fails with EBADF, leaving the sets as they were.
        for (int descriptor = 0; descriptor < count; descriptor++)
            if ((wanted[descriptor / 64] & 1UL << (descriptor % 64)) != 0 && Lookup(descriptor) is null) return -EBADF;
        long deadline = timeout < 0 ? long.MaxValue : Stopwatch.GetTimestamp() + timeout * Stopwatch.Frequency / 1000;
        int ready;
        lock (ioChanged)
        {
            Interlocked.Increment(ref ioWaiters);
            try
            {
                while (true)
                {
                    ready = 0;
                    canRead.Clear();
                    canWrite.Clear();
                    for (int descriptor = 0; descriptor < count; descriptor++)
                    {
                        int word = descriptor / 64;
                        ulong bit = 1UL << (descriptor % 64);
                        if ((wanted[word] & bit) == 0) continue;
                        short state = Readiness(descriptor, POLLIN | POLLOUT);
                        if (state == POLLNVAL) return -EBADF;
                        if (read != null && (read[word] & bit) != 0 && (state & (POLLIN | POLLHUP | POLLERR)) != 0) { canRead[word] |= bit; ready++; }
                        if (write != null && (write[word] & bit) != 0 && (state & (POLLOUT | POLLERR)) != 0) { canWrite[word] |= bit; ready++; }
                    }
                    if (ready > 0 || timeout == 0 || !WaitForIo(deadline)) break;
                }
            }
            finally { Interlocked.Decrement(ref ioWaiters); }
        }
        // Each set keeps its ready descriptors; exceptional conditions (out-of-band data) never occur on host files and pipes.
        for (int word = 0; word < words; word++)
        {
            if (read != null) read[word] = canRead[word];
            if (write != null) write[word] = canWrite[word];
            if (exceptional != null) exceptional[word] = 0;
        }
        return ready;
    }

    // ppoll and pselect6 take a signal mask that holds during the wait. A pending signal it unblocks ends the call with
    // EINTR after its handler ran, unless a descriptor is ready at once, as on Linux. Signals raised in the process are
    // delivered on the raising thread, so none arrives during the wait itself.

    private static long Ppoll(PollDescriptor* entries, int count, Timespec* timeout, ulong* mask, long maskSize)
    {
        int milliseconds = timeout == null ? -1 : MillisecondsFromTimespec(timeout);
        if (mask == null || milliseconds == InvalidTimeout) return Poll(entries, count, milliseconds);
        if (maskSize != sizeof(ulong)) return -EINVAL;
        if (UnblocksPending(*mask))
        {
            long ready = Poll(entries, count, 0);
            return ready != 0 ? ready : Interrupted(*mask);
        }
        ulong saved = BlockedSignals;
        BlockedSignals = *mask;
        try { return Poll(entries, count, milliseconds); }
        finally { BlockedSignals = saved; }
    }

    /// <summary>pselect6; its sixth argument points to { const sigset_t *mask; size_t size; }.</summary>
    private static long Pselect(int count, ulong* read, ulong* write, ulong* exceptional, Timespec* timeout, long* maskArgument)
    {
        int milliseconds = timeout == null ? -1 : MillisecondsFromTimespec(timeout);
        ulong* mask = maskArgument == null ? null : (ulong*)maskArgument[0];
        if (mask == null || milliseconds == InvalidTimeout) return Select(count, read, write, exceptional, milliseconds);
        if (maskArgument[1] != sizeof(ulong)) return -EINVAL;
        if (UnblocksPending(*mask))
        {
            long ready = Select(count, read, write, exceptional, 0);
            return ready != 0 ? ready : Interrupted(*mask);
        }
        ulong saved = BlockedSignals;
        BlockedSignals = *mask;
        try { return Select(count, read, write, exceptional, milliseconds); }
        finally { BlockedSignals = saved; }
    }

    private static bool UnblocksPending(ulong mask)
    {
        ulong pending;
        PendingSignals(&pending);
        return (pending & ~mask) != 0;
    }

    /// <summary>Runs the handlers of the pending signals <paramref name="mask"/> unblocks, with that mask in place, then restores the thread's mask.</summary>
    private static long Interrupted(ulong mask)
    {
        ulong saved = BlockedSignals;
        BlockedSignals = mask;
        BlockedSignals = saved;
        return -EINTR;
    }

    /// <summary>Waits on <see cref="ioChanged"/> (which the caller holds) until a change or the deadline; false at the deadline.</summary>
    private static bool WaitForIo(long deadline)
    {
        if (deadline == long.MaxValue) { Monitor.Wait(ioChanged); return true; }
        int milliseconds = MillisecondsUntil(deadline);
        if (milliseconds == 0) return false;
        Monitor.Wait(ioChanged, milliseconds);
        return true;
    }

    /// <summary>Marks an invalid timeout argument of select, pselect6 or ppoll (EINVAL); any other negative value waits forever.</summary>
    private const int InvalidTimeout = int.MinValue;

    /// <summary>A timeval as milliseconds, rounded up; at most int.MaxValue (24.8 days), which poll and select wait in turns.</summary>
    private static int MillisecondsFromTimeval(long* time) =>
        time[0] < 0 || time[1] is < 0 or >= 1_000_000 ? InvalidTimeout
        : time[0] >= int.MaxValue / 1000 ? int.MaxValue : (int)Math.Min(int.MaxValue, time[0] * 1000 + (time[1] + 999) / 1000);

    private static int MillisecondsFromTimespec(Timespec* time) =>
        time->Duration is TimeSpan duration ? (int)Math.Min(int.MaxValue, Math.Ceiling(duration.TotalMilliseconds)) : InvalidTimeout;
}
