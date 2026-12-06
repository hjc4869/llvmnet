using System.IO.Enumeration;
using System.Text;
using static LlvmNet.Runtime.Linux;

namespace LlvmNet.Runtime;

/// <summary>Paths, metadata, directories and links.</summary>
public static unsafe partial class HostSyscalls
{
    private static int fileCreationMask = -1;          // the program's umask; until it sets one, the host process's

    /// <summary>
    /// The umask the host process runs with, which the host's kernel applies to every file and directory the layer
    /// creates. Linux reports it in /proc/self/status; elsewhere it is unknown (null).
    /// </summary>
    private static class HostFileCreationMask
    {
        internal static readonly int? Value = Read();

        private static int? Read()
        {
            if (!OperatingSystem.IsLinux()) return null;
            try
            {
                foreach (string line in File.ReadLines("/proc/self/status"))
                    if (line.StartsWith("Umask:", StringComparison.Ordinal)) return Convert.ToInt32(line[6..].Trim(), 8) & 0x1ff;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException) { }
            return null;
        }
    }

    /// <summary>The program's umask: the host process's until the program sets one, as a native program inherits it (022 where unknown).</summary>
    private static int FileCreationMask
    {
        get
        {
            int mask = Volatile.Read(ref fileCreationMask);
            if (mask >= 0) return mask;
            Interlocked.CompareExchange(ref fileCreationMask, HostFileCreationMask.Value ?? 0x12, -1);
            return Volatile.Read(ref fileCreationMask);
        }
    }

    private static long SetFileCreationMask(int mask)
    {
        _ = FileCreationMask;
        return Interlocked.Exchange(ref fileCreationMask, mask & 0x1ff);
    }

    /// <summary>The mode bits a file or directory the program creates with <paramref name="mode"/> gets.</summary>
    private static UnixFileMode CreationMode(int mode) => (UnixFileMode)(mode & 0x1ff & ~FileCreationMask);

    /// <summary>
    /// Whether a file or directory just created with <paramref name="mode"/> lost bits to the host's umask on top of the
    /// program's, so the layer must set its mode again (review 1.87: umask(0) then open 0666 made 0644).
    /// </summary>
    private static bool HostUmaskCut(UnixFileMode mode) => HostFileCreationMask.Value is not int host || ((int)mode & host) != 0;

    /// <summary>The entry itself when <paramref name="path"/> is a symbolic link (dangling or not), otherwise null.</summary>
    private static FileSystemInfo? SymbolicLinkAt(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is null ? null : info;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What stat (following links) sees at <paramref name="path"/>; null when nothing exists there, and <see cref="Unreachable"/> says why.</summary>
    private static FileSystemInfo? Target(string path)
    {
        if (HostPaths.IsExecutableLink(path) && ProcessRuntime.Executable is string executable) path = executable;
        string final;
        try { final = FinalPath(path); }
        catch (HostException) { return null; }
        if (Directory.Exists(final)) return new DirectoryInfo(final);
        return File.Exists(final) ? new FileInfo(final) : null;
    }

    /// <summary>The target of the symbolic link at <paramref name="path"/> as the host names it, or null when it is none; /proc/self/exe is a link on every host.</summary>
    private static string? LinkTarget(string path) => path switch
    {
        _ when HostPaths.IsExecutableLink(path) => ProcessRuntime.Executable,
        "/proc/self" when HostPaths.IsProcessDirectory(path) => Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ when HostPaths.IsProcessDirectory(path) => null,
        _ => SymbolicLinkAt(path)?.LinkTarget
    };

    /// <summary>The errno when following <paramref name="path"/> finds nothing: for a symbolic link, the error of its final target (ELOOP for a loop).</summary>
    private static long Unreachable(string path)
    {
        if (SymbolicLinkAt(path) is null) return Missing(path);
        try { return Missing(FinalPath(path)); }
        catch (UnauthorizedAccessException) { return -EACCES; }
        catch (IOException error) { return -Errno(error); }
    }

    /// <summary>Whether a path the host serves itself names a file: a <see cref="VirtualFile"/>, or /proc/self/exe.</summary>
    private static bool IsVirtualFile(string path) => VirtualFile(path) is not null || HostPaths.IsExecutableLink(path);

    /// <summary>
    /// What a file the host serves itself is, as stat and access see it without opening it: its st_mode and size, or null
    /// for any other path. Devices are 0666, the identity files and time zones read-only regular files (0444), and a
    /// /dev/stdout or /dev/fd/N that names no file by name (ResolveEntry handles those) the pipe or terminal it is.
    /// </summary>
    private static (uint Mode, long Size)? VirtualFile(string path)
    {
        switch (path)
        {
            case "/dev/urandom" or "/dev/random" or "/dev/null" or "/dev/zero" or "/dev/tty":
                return (S_IFCHR | 0x1b6, 0);
            case "/etc/passwd":
                return (S_IFREG | 0x124, Encoding.UTF8.GetByteCount(PasswordFile()));
            case "/etc/group":
                return (S_IFREG | 0x124, Encoding.UTF8.GetByteCount(GroupFile()));
        }
        int named = NamedDescriptor(path);
        if (named >= 0)
        {
            OpenFile file = Lookup(named) ?? throw new HostException(ENOENT);
            return file.Stream is MemoryStream memory ? (S_IFREG | 0x124, memory.Length)
                : file.Kind == FileKind.Pipe || file.Kind == FileKind.Console && !file.Terminal ? (S_IFIFO | 0x180, 0)
                : file.Kind == FileKind.Console ? (S_IFCHR | 0x190, 0) : (S_IFCHR | 0x1b6, 0);
        }
        return HostZoneInfo.Image(path) is byte[] zone ? (S_IFREG | 0x124, zone.Length) : null;
    }

    /// <summary>Whether a call names its descriptor itself: AT_EMPTY_PATH with an empty path.</summary>
    private static bool NamesDescriptor(nint pathPointer, int flags) => (flags & AT_EMPTY_PATH) != 0 && pathPointer != 0 && *(byte*)pathPointer == 0;

    /// <summary>Whether two host paths name one file by name, case aside on Windows, whose file names ignore case.</summary>
    private static bool SameFile(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// st_ino. .NET does not report the host's inode numbers, so the layer derives one from the full path: a 64-bit FNV-1a
    /// hash, the same in every run (string hash codes are not), of the path in upper case on Windows, whose file names
    /// ignore case. Hard links of one file get different numbers.
    /// </summary>
    private static ulong InodeOf(string path)
    {
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) full = full.ToUpperInvariant();
        ulong hash = 14695981039346656037;
        foreach (char character in full)
        {
            hash ^= character;
            hash *= 1099511628211;
        }
        return Math.Max(hash, 2);
    }

    /// <summary>The owner bits decide, since the process owns every file it can see.</summary>
    private static long Permitted(uint permissions, int mode) =>
        (mode & R_OK) != 0 && (permissions & 0x100) == 0 || (mode & W_OK) != 0 && (permissions & 0x80) == 0 ||
        (mode & X_OK) != 0 && (permissions & 0x40) == 0 ? -EACCES : 0;

    private static uint PermissionsOf(FileSystemInfo info, bool directory)
    {
        if (!OperatingSystem.IsWindows()) return (uint)info.UnixFileMode & 0xfff;
        uint permissions = directory || Runnable(info) ? 0x1edu : 0x1a4u;    // 0755, 0644
        return (info.Attributes & FileAttributes.ReadOnly) != 0 ? permissions & ~0x92u : permissions;
    }

    /// <summary>The mode bits stat reports for an open file on Windows, as for its path; 0644 once it is gone.</summary>
    private static uint WindowsPermissions(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? PermissionsOf(info, directory: false) : 0x1a4u;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0x1a4u; }
    }

    /// <summary>
    /// On Windows, which has no mode bits, whether a file counts as executable (stat's x bits, access's X_OK): what
    /// Windows runs by its extension (.exe, .com, .bat, .cmd) and a file without an extension that starts with "#!",
    /// which posix_spawn runs through the shell or, for an llvmnet launcher, through its payload. Programs that look for
    /// a tool by testing X_OK (Clang's and Flang's drivers finding themselves for -cc1 and -fc1) need it.
    /// </summary>
    private static bool Runnable(FileSystemInfo info)
    {
        string extension = Path.GetExtension(info.Name);
        if (extension.Length != 0)
            return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".com", StringComparison.OrdinalIgnoreCase);
        try
        {
            using FileStream stream = new(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.ReadByte() == '#' && stream.ReadByte() == '!';
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static long StatPath(int directory, nint pathPointer, nint buffer, int flags)
    {
        Stat* stat = (Stat*)buffer;
        *stat = default;
        stat->Links = 1;
        stat->User = UserId;
        stat->Group = GroupId;
        stat->BlockSize = 4096;
        string path;
        if ((flags & AT_EMPTY_PATH) != 0 && (pathPointer == 0 || *(byte*)pathPointer == 0))
        {
            using FileHold held = Hold(directory);
            OpenFile? file = directory == AT_FDCWD ? null : held.File;
            if (directory == AT_FDCWD) path = Directory.GetCurrentDirectory();
            else if (file is null) return -EBADF;
            else if (RedirectedFile(file) is FileStream redirected)
                using (redirected)
                {
                    stat->Device = 1;
                    stat->Inode = (ulong)(uint)file.GetHashCode() + 2;
                    stat->Mode = S_IFREG | (OperatingSystem.IsWindows() ? 0x1a4u : (uint)File.GetUnixFileMode(redirected.SafeFileHandle) & 0xfff);
                    stat->Size = redirected.Length;
                    stat->Blocks = (stat->Size + 511) / 512;
                    stat->Access = Timespec.From(File.GetLastAccessTimeUtc(redirected.SafeFileHandle));
                    stat->Modification = stat->Change = Timespec.From(File.GetLastWriteTimeUtc(redirected.SafeFileHandle));
                    return 0;
                }
            else if (file.Path is null)
            {
                stat->Device = 1;
                stat->Inode = (ulong)(uint)file.GetHashCode() + 2;
                stat->Mode = file.Kind switch
                {
                    FileKind.Pipe => S_IFIFO | 0x180,
                    FileKind.Console => file.Terminal ? S_IFCHR | 0x190 : S_IFIFO | 0x180,
                    _ when file.Stream is MemoryStream => S_IFREG | 0x124,
                    _ => S_IFCHR | 0x1b6
                };
                if (file.Stream is MemoryStream memory) stat->Size = memory.Length;
                return 0;
            }
            else if (file.Stream is FileStream stream)
            {
                // An open file may already be unlinked (tmpfile), so its metadata comes from the handle.
                stat->Device = 1;
                stat->Inode = InodeOf(file.Path);
                stat->Mode = S_IFREG | (OperatingSystem.IsWindows() ? WindowsPermissions(file.Path) : (uint)File.GetUnixFileMode(stream.SafeFileHandle) & 0xfff);
                stat->Size = RandomAccess.GetLength(stream.SafeFileHandle);
                stat->Blocks = (stat->Size + 511) / 512;
                stat->Access = Timespec.From(File.GetLastAccessTimeUtc(stream.SafeFileHandle));
                stat->Modification = stat->Change = Timespec.From(File.GetLastWriteTimeUtc(stream.SafeFileHandle));
                return 0;
            }
            else
            {
                path = file.Path;
                // O_PATH with O_NOFOLLOW opens a symbolic link itself, which fstat describes.
                if ((file.Flags & (O_PATH | O_NOFOLLOW)) == (O_PATH | O_NOFOLLOW)) flags |= AT_SYMLINK_NOFOLLOW;
            }
        }
        else path = Resolve(directory, pathPointer);
        if (VirtualFile(path) is (uint mode, long size))
        {
            stat->Device = 1;
            stat->Inode = InodeOf(path);
            stat->Mode = mode;
            stat->Size = size;
            return 0;
        }
        // On a host without /proc, /proc and /proc/<pid> are directories and /proc/self a link to the latter, as readlink says.
        if (HostPaths.IsProcessDirectory(path))
        {
            bool selfLink = path == "/proc/self" && (flags & AT_SYMLINK_NOFOLLOW) != 0;
            string process = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            stat->Device = 1;
            stat->Inode = InodeOf(path == "/proc/self" && !selfLink ? "/proc/" + process : path);
            stat->Mode = selfLink ? S_IFLNK | 0x1ff : S_IFDIR | 0x16d;
            stat->Size = selfLink ? process.Length : 0;
            return 0;
        }
        FileSystemInfo? info;
        // /proc/self/exe has the times of the executable it names.
        if ((flags & AT_SYMLINK_NOFOLLOW) != 0 && (HostPaths.IsExecutableLink(path) ? Target(path) : SymbolicLinkAt(path)) is FileSystemInfo link &&
            LinkTarget(path) is string target)
        {
            stat->Device = 1;
            stat->Inode = InodeOf(path);
            stat->Mode = S_IFLNK | 0x1ff;
            stat->Size = Encoding.UTF8.GetByteCount(HostPaths.ToProgram(target));
            stat->Access = Timespec.From(link.LastAccessTimeUtc);
            stat->Modification = stat->Change = Timespec.From(link.LastWriteTimeUtc);
            return 0;
        }
        info = Target(path);
        if (info is null) return Unreachable(path);
        bool isDirectory = info is DirectoryInfo;
        stat->Device = 1;
        stat->Inode = InodeOf(info.FullName);
        stat->Mode = (isDirectory ? S_IFDIR : S_IFREG) | PermissionsOf(info, isDirectory);
        stat->Size = isDirectory ? 4096 : ((FileInfo)info).Length;
        stat->Blocks = (stat->Size + 511) / 512;
        stat->Access = Timespec.From(info.LastAccessTimeUtc);
        stat->Modification = stat->Change = Timespec.From(info.LastWriteTimeUtc);
        return 0;
    }

    /// <summary>access, faccessat and faccessat2 (<paramref name="flags"/>: AT_EACCESS, AT_SYMLINK_NOFOLLOW, AT_EMPTY_PATH).</summary>
    private static long Access(int directory, nint pathPointer, int mode, int flags)
    {
        if ((mode & ~(R_OK | W_OK | X_OK)) != 0 || (flags & ~(AT_EACCESS | AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH)) != 0) return -EINVAL;
        string path;
        if (NamesDescriptor(pathPointer, flags) && directory != AT_FDCWD)
        {
            // The descriptor's file, through its handle where it has one, so an unlinked file works.
            using FileHold held = Hold(directory);
            if (held.File is not OpenFile file) return -EBADF;
            if (file.Stream is FileStream stream && !OperatingSystem.IsWindows()) return Permitted((uint)File.GetUnixFileMode(stream.SafeFileHandle), mode);
            if (file.Path is null) return Permitted(file.Kind == FileKind.Pipe ? 0x180u : 0x1b6u, mode);
            path = file.Path;
        }
        else path = NamesDescriptor(pathPointer, flags) ? Directory.GetCurrentDirectory() : Resolve(directory, pathPointer);
        if (VirtualFile(path) is (uint virtualMode, _)) return Permitted(virtualMode, mode);
        if (HostPaths.IsProcessDirectory(path)) return Permitted(0x16d, mode);
        // A symbolic link itself (AT_SYMLINK_NOFOLLOW) has mode 0777.
        if ((flags & AT_SYMLINK_NOFOLLOW) != 0 && SymbolicLinkAt(path) is not null) return 0;
        FileSystemInfo? info = Target(path);
        if (info is null) return Unreachable(path);
        return Permitted(PermissionsOf(info, info is DirectoryInfo), mode);
    }

    private static long DirectoryEntries(int descriptor, byte* buffer, int count)
    {
        OpenFile? file = Lookup(descriptor);
        if (file is null || file.PathOnly) return -EBADF;
        if (file.Kind != FileKind.Directory) return -ENOTDIR;
        // One listing and position per open directory, which threads reading or rewinding it at once share.
        lock (file) return DirectoryEntries(file, buffer, count);
    }

    private static long DirectoryEntries(OpenFile file, byte* buffer, int count)
    {
        if (file.Entries is null)
        {
            // Types come from the directory entries themselves, as readdir reports them, so listing a directory the
            // process may read but not search works; a type that needs a lookup it may not do is DT_UNKNOWN.
            file.Entries = [(".", DT_DIR), ("..", DT_DIR)];
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            file.Entries.AddRange(new FileSystemEnumerable<(string, byte)>(file.Path!, EntryOf, options));
        }
        int written = 0;
        while (file.EntryIndex < file.Entries.Count)
        {
            (string name, byte type) = file.Entries[file.EntryIndex];
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            int length = (19 + bytes.Length + 1 + 7) & ~7;
            if (written + length > count) break;
            // struct linux_dirent64: d_ino, d_off (the position after this entry), d_reclen, d_type, d_name.
            byte* record = buffer + written;
            new Span<byte>(record, length).Clear();
            *(ulong*)record = InodeOf(Path.Combine(file.Path!, name));
            *(long*)(record + 8) = file.EntryIndex + 1;
            *(ushort*)(record + 16) = (ushort)length;
            record[18] = type;
            bytes.CopyTo(new Span<byte>(record + 19, bytes.Length));
            written += length;
            file.EntryIndex++;
        }
        return written == 0 && file.EntryIndex < file.Entries.Count ? -EINVAL : written;
    }

    private static (string Name, byte Type) EntryOf(ref FileSystemEntry entry)
    {
        byte type;
        try { type = (entry.Attributes & FileAttributes.ReparsePoint) != 0 ? DT_LNK : entry.IsDirectory ? DT_DIR : DT_REG; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { type = 0; }
        return (entry.FileName.ToString(), type);
    }

    private static long MakeDirectory(int directory, nint pathPointer, int mode)
    {
        string path = ResolveEntry(directory, pathPointer, out PathEnd end);
        if (end is PathEnd.Dot or PathEnd.DotDot || File.Exists(path) || Directory.Exists(path) || SymbolicLinkAt(path) is not null) return -EEXIST;
        if (!Directory.Exists(Path.GetDirectoryName(path))) return Missing(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else
        {
            UnixFileMode created = CreationMode(mode);
            Directory.CreateDirectory(path, created);
            if (HostUmaskCut(created)) File.SetUnixFileMode(path, created);
        }
        return 0;
    }

    private static long Unlink(int directory, nint pathPointer, int flags)
    {
        if ((flags & ~AT_REMOVEDIR) != 0) return -EINVAL;
        string path = ResolveEntry(directory, pathPointer, out PathEnd end);
        bool link = SymbolicLinkAt(path) is not null;
        if ((flags & AT_REMOVEDIR) != 0)
        {
            // rmdir refuses a final "." (EINVAL) and ".." (never empty); a trailing slash changes nothing, links are not followed.
            if (end == PathEnd.Dot) return -EINVAL;
            if (end == PathEnd.DotDot) return -ENOTEMPTY;
            if (link || File.Exists(path)) return -ENOTDIR;
            if (!Directory.Exists(path)) return Missing(path);
            if (HasEntries(path)) return -ENOTEMPTY;
            Directory.Delete(path);
            return 0;
        }
        // unlink removes no directory, and with a trailing slash names one, so whatever is there is refused.
        if (end is PathEnd.Dot or PathEnd.DotDot) return -EISDIR;
        if (end == PathEnd.Slash) return !link && Directory.Exists(path) ? -EISDIR : link || File.Exists(path) ? -ENOTDIR : Missing(path);
        if (link)
        {
            DeleteLink(path);
            return 0;
        }
        if (Directory.Exists(path)) return -EISDIR;
        if (!File.Exists(path)) return Missing(path);
        File.Delete(path);
        return 0;
    }

    private static long Rename(int fromDirectory, nint from, int toDirectory, nint to, int flags)
    {
        if ((flags & ~RENAME_NOREPLACE) != 0) return -EINVAL;
        string source = ResolveEntry(fromDirectory, from, out PathEnd sourceEnd), destination = ResolveEntry(toDirectory, to, out PathEnd destinationEnd);
        // "." and ".." can be neither renamed nor replaced.
        if (sourceEnd is PathEnd.Dot or PathEnd.DotDot || destinationEnd is PathEnd.Dot or PathEnd.DotDot) return -EBUSY;
        bool sourceLink = SymbolicLinkAt(source) is not null, destinationLink = SymbolicLinkAt(destination) is not null;
        bool sourceDirectory = !sourceLink && Directory.Exists(source);
        if (!sourceLink && !sourceDirectory && !File.Exists(source)) return Missing(source);
        // A trailing slash on either name says the source is a directory (links are not followed).
        if (!sourceDirectory && (sourceEnd == PathEnd.Slash || destinationEnd == PathEnd.Slash)) return -ENOTDIR;
        bool destinationDirectory = !destinationLink && Directory.Exists(destination);
        bool destinationExists = destinationLink || destinationDirectory || File.Exists(destination);
        if (destinationExists && (flags & RENAME_NOREPLACE) != 0) return -EEXIST;
        string sourcePath = Path.GetFullPath(source), destinationPath = Path.GetFullPath(destination);
        if (sourcePath == destinationPath) return 0;
        if (!Directory.Exists(Path.GetDirectoryName(destination))) return Missing(destination);
        // On a file system that ignores case (Windows, macOS by default) a name differing from the source only in case is
        // the source itself, which rename gives the new case; the parent then lists no entry of exactly that name.
        if (destinationExists && string.Equals(sourcePath, destinationPath, StringComparison.OrdinalIgnoreCase) && !ListsExactly(destination))
        {
            if (sourceDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
            return 0;
        }
        if (sourceDirectory)
        {
            if (destinationExists && !destinationDirectory) return -ENOTDIR;
            if (destinationPath.StartsWith(sourcePath + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return -EINVAL;
            if (destinationDirectory) return ReplaceDirectory(source, destination);
            Directory.Move(source, destination);
            return 0;
        }
        if (destinationDirectory) return -EISDIR;
        if (destinationLink) DeleteLink(destination);
        File.Move(source, destination, overwrite: true);
        return 0;
    }

    /// <summary>Whether the directory holding <paramref name="path"/> lists an entry of exactly its name, case included.</summary>
    private static bool ListsExactly(string path)
    {
        string name = Path.GetFileName(path);
        return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!).Any(entry => Path.GetFileName(entry.AsSpan()).SequenceEqual(name));
    }

    /// <summary>
    /// rename of a directory over another, which must be empty. Linux replaces it in one step; .NET refuses an existing
    /// destination, so it moves aside under a temporary name first. A move that fails puts it back, and so does a
    /// destination that turns out not to be empty, which puts the source back too; it is removed only once the source is
    /// in place. Removing an empty directory needs no permission on it, so one of mode 0000 is replaced as on Linux.
    /// </summary>
    private static long ReplaceDirectory(string source, string destination)
    {
        if (HasEntries(destination)) return -ENOTEMPTY;
        string aside = Path.Combine(Path.GetDirectoryName(destination)!, $".llvmnet-rename-{Guid.NewGuid():N}");
        Directory.Move(destination, aside);
        try { Directory.Move(source, destination); }
        catch
        {
            Directory.Move(aside, destination);
            throw;
        }
        try { Directory.Delete(aside); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Directory.Move(destination, source);
            Directory.Move(aside, destination);
            if (error is UnauthorizedAccessException) throw;
            return -ENOTEMPTY;
        }
        return 0;
    }

    /// <summary>
    /// Whether a directory has entries. One the process may not list (mode 0000) counts as empty: removing or replacing
    /// an empty directory needs no permission on the directory itself, and the host refuses a full one (ENOTEMPTY).
    /// </summary>
    private static bool HasEntries(string path)
    {
        try { return Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes a symbolic link itself. Windows keeps directory links apart from file links; Unix removes either the same way.</summary>
    private static void DeleteLink(string path)
    {
        if (OperatingSystem.IsWindows() && (File.GetAttributes(path) & FileAttributes.Directory) != 0) Directory.Delete(path);
        else File.Delete(path);
    }

    private static long SymbolicLink(nint targetPointer, int directory, nint pathPointer)
    {
        string target = Text(targetPointer), path = ResolveEntry(directory, pathPointer, out PathEnd end);
        if (target.Length == 0) return -ENOENT;
        if (end is PathEnd.Dot or PathEnd.DotDot || File.Exists(path) || Directory.Exists(path) || SymbolicLinkAt(path) is not null) return -EEXIST;
        // A new name with a trailing slash names a directory, which a link is not.
        if (end == PathEnd.Slash) return -ENOENT;
        if (!Directory.Exists(Path.GetDirectoryName(path))) return Missing(path);
        // A link to a directory must be a directory link on Windows; on Unix both calls create the same link.
        string hostTarget = HostPaths.ToHost(target);
        string resolvedTarget = Path.IsPathRooted(hostTarget) ? hostTarget : Path.Combine(Path.GetDirectoryName(path)!, hostTarget);
        if (Directory.Exists(resolvedTarget)) Directory.CreateSymbolicLink(path, hostTarget);
        else File.CreateSymbolicLink(path, hostTarget);
        return 0;
    }

    private static long ReadLink(int directory, nint pathPointer, byte* buffer, long size)
    {
        if (size <= 0) return -EINVAL;
        string path = Resolve(directory, pathPointer);
        string? target = HostPaths.ToProgram(LinkTarget(path));
        if (target is null) return File.Exists(path) || Directory.Exists(path) || HostPaths.IsProcessDirectory(path) ? -EINVAL : Missing(path);
        byte[] bytes = Encoding.UTF8.GetBytes(target);
        int length = (int)Math.Min(bytes.Length, size);
        bytes.AsSpan(0, length).CopyTo(new Span<byte>(buffer, length));
        return length;
    }

    /// <summary>
    /// The path behind a descriptor (null path) or a path argument; null with <paramref name="error"/> set otherwise. An
    /// O_PATH descriptor serves only the calls that take one (<paramref name="pathOnly"/>); futimens fails on it with EBADF.
    /// </summary>
    /// <remarks>
    /// fchmod and fchown take O_PATH descriptors although Linux refuses them with EBADF: musl retries them through
    /// /proc/self/fd/N, which succeeds on Linux, but in portable mode that path names a descriptor of the .NET process,
    /// not the program's. Acting on the descriptor's file gives what a musl program on Linux gets.
    /// </remarks>
    private static string? PathOf(int directory, nint pathPointer, out long error, bool pathOnly = false)
    {
        error = 0;
        if (pathPointer != 0) return Resolve(directory, pathPointer);
        OpenFile? file = Lookup(directory);
        if (file is null || file.PathOnly && !pathOnly) error = -EBADF;
        else if (file.Path is null) error = -EINVAL;
        return error == 0 ? file!.Path : null;
    }

    private static long ChangeMode(int directory, nint pathPointer, int mode)
    {
        using (FileHold held = Hold(pathPointer == 0 ? directory : -1))
            if (held.File?.Stream is FileStream stream && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(stream.SafeFileHandle, (UnixFileMode)(mode & 0xfff));
                return 0;
            }
        string? path = PathOf(directory, pathPointer, out long error, pathOnly: true);
        if (path is null) return error;
        if (Target(path) is not FileSystemInfo info) return Unreachable(path);
        if (OperatingSystem.IsWindows())
            info.Attributes = (mode & 0x80) == 0 ? info.Attributes | FileAttributes.ReadOnly : info.Attributes & ~FileAttributes.ReadOnly;
        else File.SetUnixFileMode(info.FullName, (UnixFileMode)(mode & 0xfff));
        return 0;
    }

    /// <summary>
    /// chown, lchown (AT_SYMLINK_NOFOLLOW), fchown (a null path) and fchownat. Ownership cannot change: every file belongs
    /// to the one user and group, so the call checks that the file is there and succeeds only for those ids or -1.
    /// </summary>
    private static long ChangeOwner(int directory, nint pathPointer, int user, int group, int flags)
    {
        if ((flags & ~(AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH)) != 0) return -EINVAL;
        if (pathPointer == 0 || NamesDescriptor(pathPointer, flags) && directory != AT_FDCWD)
        {
            // An open file is there even once unlinked. O_PATH descriptors are taken, as for fchmod (see PathOf).
            if (Lookup(directory) is null) return -EBADF;
        }
        else if (!NamesDescriptor(pathPointer, flags))
        {
            string path = Resolve(directory, pathPointer);
            bool there = VirtualFile(path) is not null || (flags & AT_SYMLINK_NOFOLLOW) != 0 && SymbolicLinkAt(path) is not null || Target(path) is not null;
            if (!there) return Unreachable(path);
        }
        return user is -1 or UserId && group is -1 or GroupId ? 0 : -EPERM;
    }

    private static long TruncatePath(nint pathPointer, long length)
    {
        string path = Resolve(AT_FDCWD, pathPointer);
        if (length < 0) return -EINVAL;
        if (Target(path) is not FileSystemInfo info) return Unreachable(path);
        if (info is DirectoryInfo) return -EISDIR;
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        stream.SetLength(length);
        return 0;
    }

    private static long CurrentDirectory(byte* buffer, long size)
    {
        byte[] path = Encoding.UTF8.GetBytes(HostPaths.ToProgram(Directory.GetCurrentDirectory()));
        if (path.Length + 1 > size) return -ERANGE;
        path.CopyTo(new Span<byte>(buffer, path.Length));
        buffer[path.Length] = 0;
        return path.Length + 1;
    }

    private static long ChangeDirectory(nint pathPointer)
    {
        string path = Resolve(AT_FDCWD, pathPointer);
        if (Target(path) is not FileSystemInfo info) return Unreachable(path);
        if (info is not DirectoryInfo) return -ENOTDIR;
        Directory.SetCurrentDirectory(path);
        return 0;
    }

    private static long ChangeDirectory(int descriptor)
    {
        OpenFile? file = Lookup(descriptor);
        if (file is null) return -EBADF;
        if (file.Kind != FileKind.Directory) return -ENOTDIR;
        Directory.SetCurrentDirectory(file.Path!);
        return 0;
    }

    /// <summary>
    /// utimes (timeval pairs) and utimensat (timespec pairs, UTIME_NOW, UTIME_OMIT; AT_SYMLINK_NOFOLLOW sets a link's own
    /// times, AT_EMPTY_PATH names the descriptor); a null path names the descriptor (futimens) and takes no flags.
    /// </summary>
    private static long SetTimes(int directory, nint pathPointer, long* times, bool microseconds, int flags)
    {
        if ((flags & ~(AT_SYMLINK_NOFOLLOW | AT_EMPTY_PATH)) != 0 || pathPointer == 0 && flags != 0) return -EINVAL;
        // Both times are checked before either is set; with both omitted there is nothing to do, and Linux looks nothing up.
        Span<long> fractions = stackalloc long[2];
        for (int index = 0; index < 2; index++)
        {
            long fraction = times == null ? UTIME_NOW : times[index * 2 + 1];
            if (microseconds && times != null) fraction = fraction is < 0 or >= 1_000_000 ? -1 : fraction * 1000;
            if (fraction is not (UTIME_NOW or UTIME_OMIT) && fraction is < 0 or >= 1_000_000_000) return -EINVAL;
            fractions[index] = fraction;
        }
        if (fractions[0] == UTIME_OMIT && fractions[1] == UTIME_OMIT) return 0;
        // futimens on an open file works through its handle, even after the file was unlinked.
        bool descriptor = pathPointer == 0 || NamesDescriptor(pathPointer, flags) && directory != AT_FDCWD;
        using FileHold held = Hold(descriptor ? directory : -1);
        FileStream? handle = held.File?.Stream as FileStream;
        FileSystemInfo? info = null;
        if (handle is null)
        {
            long error = 0;
            string? path = NamesDescriptor(pathPointer, flags) && directory == AT_FDCWD ? Directory.GetCurrentDirectory()
                : PathOf(directory, descriptor ? 0 : pathPointer, out error, pathOnly: pathPointer != 0);
            if (path is null) return error;
            info = (flags & AT_SYMLINK_NOFOLLOW) != 0 ? SymbolicLinkAt(path) ?? Target(path) : Target(path);
            if (info is null) return Unreachable(path);
        }
        DateTime now = DateTime.UtcNow;
        for (int index = 0; index < 2; index++)
        {
            long seconds = times == null ? 0 : times[index * 2], fraction = fractions[index];
            if (fraction == UTIME_OMIT) continue;
            DateTime time = fraction == UTIME_NOW ? now : DateTime.UnixEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + fraction / 100);
            if (handle is not null && index == 0) File.SetLastAccessTimeUtc(handle.SafeFileHandle, time);
            else if (handle is not null) File.SetLastWriteTimeUtc(handle.SafeFileHandle, time);
            else if (index == 0) info!.LastAccessTimeUtc = time;
            else info!.LastWriteTimeUtc = time;
        }
        return 0;
    }

    /// <summary>statfs and fstatfs from the .NET drive that holds the path; the file-system type is reported as 0 (unknown).</summary>
    private static long FileSystemStatusOf(int directory, nint pathPointer, FileSystemStatus* status)
    {
        string? path = PathOf(directory, pathPointer, out long error, pathOnly: true);
        if (path is null) return error == -EINVAL ? FillUnknown(status) : error;
        // A descriptor names its file even once unlinked; a path must lead somewhere, and the volume is its final target's.
        if (pathPointer != 0)
        {
            if (Target(path) is not FileSystemInfo target) return Unreachable(path);
            path = target.FullName;
        }
        else path = Path.GetFullPath(path);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        DriveInfo? drive = DriveInfo.GetDrives().Where(candidate => Within(path, candidate.RootDirectory.FullName, comparison))
            .MaxBy(candidate => candidate.RootDirectory.FullName.Length);
        FillUnknown(status);
        try
        {
            if (drive is { IsReady: true })
            {
                status->Blocks = drive.TotalSize / status->BlockSize;
                status->FreeBlocks = drive.TotalFreeSpace / status->BlockSize;
                status->AvailableBlocks = drive.AvailableFreeSpace / status->BlockSize;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        return 0;

        // A mount point holds the paths below it at a separator, so /mnt does not hold /mnt2.
        static bool Within(string path, string root, StringComparison comparison) =>
            path.StartsWith(root, comparison) && (path.Length == root.Length || Path.EndsInDirectorySeparator(root) || path[root.Length] == Path.DirectorySeparatorChar);

        static long FillUnknown(FileSystemStatus* status)
        {
            *status = default;
            status->BlockSize = status->FragmentSize = 4096;
            status->NameLength = 255;
            status->Files = status->FreeFiles = 1 << 20;
            return 0;
        }
    }
}
