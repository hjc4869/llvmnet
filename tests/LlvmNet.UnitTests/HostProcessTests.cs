using System.ComponentModel;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>
/// The host layer's error numbers, executable search and synthetic /etc/passwd on each host (LC-34). The Windows and macOS
/// assertions run where tests/LlvmNet.UnitTests is run on those hosts.
/// </summary>
public sealed unsafe class HostProcessTests
{
    private const int ENOENT = 2, EIO = 5, ENOEXEC = 8, EAGAIN = 11, ENOMEM = 12, EACCES = 13, ENOSPC = 28, EDEADLK = 35, ENOTEMPTY = 39, ELOOP = 40,
        EOPNOTSUPP = 95;

    /// <summary>Review 1.91: macOS numbers EDEADLK 11 (Linux's EAGAIN) and EOPNOTSUPP 102.</summary>
    [Fact]
    public void DarwinErrorNumbersBecomeLinuxOnes()
    {
        Assert.Equal(EDEADLK, HostSyscalls.FromDarwin(11));
        Assert.Equal(EAGAIN, HostSyscalls.FromDarwin(35));
        Assert.Equal(EOPNOTSUPP, HostSyscalls.FromDarwin(102));
        Assert.Equal(EOPNOTSUPP, HostSyscalls.FromDarwin(45));
        Assert.Equal(EACCES, HostSyscalls.FromDarwin(13));
    }

    /// <summary>Review 1.91: Win32 error codes for a bad executable and a symbolic-link loop.</summary>
    [Fact]
    public void Win32ErrorCodesBecomeLinuxNumbers()
    {
        Assert.Equal(ENOEXEC, HostSyscalls.FromWin32(193));
        Assert.Equal(ELOOP, HostSyscalls.FromWin32(1921));
        Assert.Equal(ENOMEM, HostSyscalls.FromWin32(8));
        Assert.Equal(EIO, HostSyscalls.FromWin32(13));
    }

    /// <summary>Review 1.91: a Win32Exception carries errno on Linux and macOS but a Win32 error code on Windows.</summary>
    [Fact]
    public void ProcessStartErrorsAreReadInTheHostsNumbering()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(ENOENT, HostSyscalls.Errno(new Win32Exception(2)));
            Assert.Equal(EACCES, HostSyscalls.Errno(new Win32Exception(5)));
            Assert.Equal(ENOMEM, HostSyscalls.Errno(new Win32Exception(8)));
            Assert.Equal(EIO, HostSyscalls.Errno(new Win32Exception(13)));
            Assert.Equal(ENOEXEC, HostSyscalls.Errno(new Win32Exception(193)));
        }
        else
        {
            Assert.Equal(ENOENT, HostSyscalls.Errno(new Win32Exception(2)));
            Assert.Equal(ENOEXEC, HostSyscalls.Errno(new Win32Exception(8)));
            Assert.Equal(EACCES, HostSyscalls.Errno(new Win32Exception(13)));
            Assert.Equal(OperatingSystem.IsMacOS() ? EDEADLK : EAGAIN, HostSyscalls.Errno(new Win32Exception(11)));
        }
    }

    /// <summary>Review 1.91: the runtime's own I/O exceptions are not errno values, whatever the low half of their HRESULT.</summary>
    [Fact]
    public void RuntimeIOExceptionsAreEIO()
    {
        Assert.Equal(EIO, HostSyscalls.Errno(new EndOfStreamException()));
        Assert.Equal(EIO, HostSyscalls.Errno(new IOException("plain")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(ENOSPC, HostSyscalls.Errno(new IOException("from errno", ENOSPC)));
    }

    /// <summary>
    /// Review 1.91 (seen by LC-35 on Windows): an I/O error the host reports keeps its meaning on every host. On Windows the
    /// Win32 code in the low half of the HRESULT was never read, so removing a full directory failed with EIO.
    /// </summary>
    [Fact]
    public void HostIOErrorsKeepTheirMeaning()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? ENOTEMPTY : EIO, HostSyscalls.Errno(new IOException("full", unchecked((int)0x80070091))));
        string directory = Directory.CreateTempSubdirectory("llvmnet-errno-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "file"), "x");
            IOException full = Assert.ThrowsAny<IOException>(() => Directory.Delete(directory));
            Assert.Equal(ENOTEMPTY, HostSyscalls.Errno(full));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Review 1.89: every line of the synthetic /etc/passwd has seven fields, also with a Windows home directory.</summary>
    [Fact]
    public void PasswordFileLinesHaveSevenFields()
    {
        foreach (string line in HostSyscalls.PasswordFile().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(line.Split(':').Length == 7, line);
    }

    /// <summary>An environment block, as posix_spawn passes envp: pointers to strings, then null.</summary>
    private sealed class Environment : IDisposable
    {
        private readonly nint[] strings;
        internal readonly nint Block;

        internal Environment(params string[] variables)
        {
            strings = variables.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
            Block = Marshal.AllocCoTaskMem((strings.Length + 1) * sizeof(nint));
            for (int index = 0; index <= strings.Length; index++) ((nint*)Block)[index] = index < strings.Length ? strings[index] : 0;
        }

        public void Dispose()
        {
            foreach (nint text in strings) Marshal.FreeCoTaskMem(text);
            Marshal.FreeCoTaskMem(Block);
        }
    }

    /// <summary>
    /// Reviews 1.88 and 4.12: the search finds PATH whatever its case on Windows (where it is spelled Path) and .bat
    /// programs there, and passes over files that cannot be executed on Unix, naming one only when nothing else is
    /// found. tests/host-threads.sh (spawnp-path) checks an empty entry.
    /// </summary>
    [Fact]
    public void ExecutableSearchFollowsTheHost()
    {
        string directory = Directory.CreateTempSubdirectory("llvmnet-find").FullName;
        string other = Directory.CreateTempSubdirectory("llvmnet-find").FullName;
        try
        {
            char separator = Path.PathSeparator;
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(directory, "tool.bat"), "@exit /b 3\r\n");
                using var path = new Environment($"Path={other}{separator}{directory}");
                Assert.Equal(Path.Combine(directory, "tool.bat"), HostSyscalls.FindExecutable("tool", true, path.Block));
                string system = System.Environment.GetFolderPath(System.Environment.SpecialFolder.System);
                using var systemPath = new Environment($"Path={system}");
                Assert.Equal(Path.Combine(system, "cmd.exe"), HostSyscalls.FindExecutable("cmd", true, systemPath.Block), StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                string plain = Path.Combine(other, "tool"), tool = Path.Combine(directory, "tool");
                File.WriteAllText(plain, "#!/bin/sh\n");
                File.WriteAllText(tool, "#!/bin/sh\n");
                File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                using var path = new Environment($"PATH={other}{separator}{directory}");
                Assert.Equal(tool, HostSyscalls.FindExecutable("tool", true, path.Block));
                using var onlyPlain = new Environment($"PATH={other}");
                Assert.Equal(plain, HostSyscalls.FindExecutable("tool", true, onlyPlain.Block));
                Assert.Null(HostSyscalls.FindExecutable("missing-here", true, path.Block));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
            Directory.Delete(other, true);
        }
    }
}
