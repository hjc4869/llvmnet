using System.Reflection;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>
/// Descriptors, waits and time conversions of the portable host layer (LC-35) where tests/c/host-errors.c, which
/// compares with a native build, cannot see the difference: CPU use during a wait, and conversions at their limits.
/// </summary>
public sealed unsafe partial class HostFilesTests
{
    private const long SysRead = 0, SysWrite = 1, SysOpen = 2, SysClose = 3, SysPoll = 7, SysFcntl = 72, SysPipe2 = 293;
    private const int ReadWrite = 2, GetStatusFlags = 3;
    private const short PollIn = 1;

    [LibraryImport("libc", EntryPoint = "gettid")]
    private static partial int GetThreadId();

    /// <summary>User and system CPU time of a thread of this process, in clock ticks (/proc/self/task/tid/stat fields 14 and 15).</summary>
    private static long ThreadCpuTicks(int thread)
    {
        string stat = File.ReadAllText($"/proc/self/task/{thread}/stat");
        string[] fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return long.Parse(fields[11]) + long.Parse(fields[12]);
    }

    /// <summary>Review 1.74: a poll timeout of 923 s or more overflowed to a 100 ns wait, so the thread spun.</summary>
    [Fact]
    public void PollWithATimeoutOfThousandSecondsSleeps()
    {
        if (!OperatingSystem.IsLinux()) return;
        int* ends = (int*)NativeMemory.AllocZeroed(4, sizeof(int));
        try
        {
            Assert.Equal(0, HostSyscalls.Syscall(SysPipe2, (nint)ends, 0, 0, 0, 0, 0));
            // struct pollfd { int fd; short events; short revents; }
            ends[2] = ends[0];
            ((short*)(ends + 3))[0] = PollIn;
            nint entry = (nint)(ends + 2);
            int thread = 0;
            long result = -1;
            var poller = new Thread(() =>
            {
                Volatile.Write(ref thread, GetThreadId());
                result = HostSyscalls.Syscall(SysPoll, entry, 1, 1_000_000, 0, 0, 0);
            });
            poller.Start();
            Thread.Sleep(600);
            long ticks = ThreadCpuTicks(Volatile.Read(ref thread));
            byte one = 1;
            Assert.Equal(1, HostSyscalls.Syscall(SysWrite, ends[1], (nint)(&one), 1, 0, 0, 0));
            Assert.True(poller.Join(TimeSpan.FromSeconds(30)));
            Assert.Equal(1, result);
            Assert.True(ticks < 15, $"the waiting thread used {ticks} clock ticks of CPU in 600 ms");
        }
        finally
        {
            HostSyscalls.Syscall(SysClose, ends[0], 0, 0, 0, 0, 0);
            HostSyscalls.Syscall(SysClose, ends[1], 0, 0, 0, 0, 0);
            NativeMemory.Free(ends);
        }
    }

    /// <summary>Review 1.90: times before 1970 keep tv_nsec in [0, 10^9), as stat reports them and utimensat requires.</summary>
    [Theory]
    [InlineData(-1, -1, 999_999_900)]
    [InlineData(-9_999_999, -1, 100)]
    [InlineData(-10_000_000, -1, 0)]
    [InlineData(-1_002_500_000, -101, 750_000_000)]
    [InlineData(12_345_678, 1, 234_567_800)]
    public void TimesBeforeTheEpochHavePositiveNanoseconds(long ticks, long seconds, long nanoseconds)
    {
        Linux.Timespec time = Linux.Timespec.From(TimeSpan.FromTicks(ticks));
        Assert.Equal(seconds, time.Seconds);
        Assert.Equal(nanoseconds, time.Nanoseconds);
    }

    /// <summary>Review 1.90: timeouts beyond TimeSpan's range are the longest wait, not a wrapped negative; parts of a tick round up.</summary>
    [Theory]
    [InlineData(922_337_203_686L, 0L, long.MaxValue)]
    [InlineData(long.MaxValue, 999_999_999L, long.MaxValue)]
    [InlineData(922_337_203_684L, 999_999_999L, 9_223_372_036_850_000_000L)]
    [InlineData(922_337_203_685L, 0L, long.MaxValue)]
    [InlineData(0L, 50L, 1L)]
    [InlineData(0L, 0L, 0L)]
    [InlineData(1L, 100L, 10_000_001L)]
    public void TimeoutsSaturateAndRoundUp(long seconds, long nanoseconds, long ticks)
    {
        var time = new Linux.Timespec { Seconds = seconds, Nanoseconds = nanoseconds };
        Assert.Equal(TimeSpan.FromTicks(ticks), time.Duration);
    }

    /// <summary>Review 2.8: one failed read of /dev/urandom turned the device off for good, so every later call needed OpenSSL.</summary>
    [Fact]
    public void RandomDeviceSurvivesAPassingError()
    {
        if (!OperatingSystem.IsLinux()) return;
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo device = typeof(HostRandom).GetField("device", Private)!, unavailable = typeof(HostRandom).GetField("deviceUnavailable", Private)!;
        object gate = typeof(HostRandom).GetField("gate", Private)!.GetValue(null)!;
        lock (gate)
        {
            // Reading /proc/self/mem at address 0 fails with EIO, as a device read can for a moment.
            (device.GetValue(null) as FileStream)?.Dispose();
            device.SetValue(null, new FileStream("/proc/self/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0));
            HostRandom.Fill(new byte[16]);
            Assert.False((bool)unavailable.GetValue(null)!);
            HostRandom.Fill(new byte[16]);
            Assert.Equal("/dev/urandom", (device.GetValue(null) as FileStream)?.Name);
        }
    }

    /// <summary>Review 1.94: /dev/tty opened for reading and writing was standard output alone, so reads failed with EBADF.</summary>
    [Fact]
    public void TerminalOpensForReadingAndWriting()
    {
        byte* path = stackalloc byte[] { (byte)'/', (byte)'d', (byte)'e', (byte)'v', (byte)'/', (byte)'t', (byte)'t', (byte)'y', 0 };
        long terminal = HostSyscalls.Syscall(SysOpen, (nint)path, ReadWrite, 0, 0, 0, 0);
        Assert.True(terminal >= 0, $"open /dev/tty: {terminal}");
        try
        {
            Assert.Equal(ReadWrite, HostSyscalls.Syscall(SysFcntl, terminal, GetStatusFlags, 0, 0, 0, 0) & 3);
            byte unused;
            Assert.Equal(0, HostSyscalls.Syscall(SysRead, terminal, (nint)(&unused), 0, 0, 0, 0));
            Assert.Equal(0, HostSyscalls.Syscall(SysWrite, terminal, (nint)(&unused), 0, 0, 0, 0));
        }
        finally { HostSyscalls.Syscall(SysClose, terminal, 0, 0, 0, 0, 0); }
    }

    [Theory]
    [InlineData(-1L, 0L)]
    [InlineData(0L, -1L)]
    [InlineData(0L, 1_000_000_000L)]
    public void InvalidTimeoutsHaveNoDuration(long seconds, long nanoseconds) =>
        Assert.Null(new Linux.Timespec { Seconds = seconds, Nanoseconds = nanoseconds }.Duration);
}
