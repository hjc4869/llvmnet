using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>Threads and entropy as the host layer provides them for musl (LC-34): what a cloned thread starts with, and getrandom.</summary>
public sealed unsafe class HostThreadsTests
{
    private const long SysRtSigprocmask = 14, SysGetrandom = 318, EINVAL = 22;
    private const int SigBlock = 0, SigSetmask = 2;
    private const ulong Usr1 = 1UL << (10 - 1);
    private static ulong childMask = ulong.MaxValue;
    private static int childDone;

    private static int ReadMask(nint unused)
    {
        ulong mask;
        HostSyscalls.Syscall(SysRtSigprocmask, SigBlock, 0, (nint)(&mask), 8, 0, 0);
        childMask = mask;
        Volatile.Write(ref childDone, 1);
        return 0;
    }

    /// <summary>Review 1.94: a thread starts with its creator's signal mask, as with clone; musl's C11 threads rely on it.</summary>
    [Fact]
    public void AClonedThreadStartsWithItsCreatorsSignalMask()
    {
        ulong saved, block = Usr1;
        Assert.Equal(0, HostSyscalls.Syscall(SysRtSigprocmask, SigBlock, (nint)(&block), (nint)(&saved), 8, 0, 0));
        try
        {
            delegate* managed<nint, int> body = &ReadMask;
            Assert.True(HostSyscalls.Clone((nint)body, 0, 0, 0, 0, 0, 0) > 0);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref childDone) == 1, TimeSpan.FromSeconds(30)));
            Assert.Equal(saved | Usr1, childMask);
        }
        finally
        {
            HostSyscalls.Syscall(SysRtSigprocmask, SigSetmask, (nint)(&saved), 0, 8, 0, 0);
        }
    }

    private static long Getrandom(byte* buffer, long length, int flags) => HostSyscalls.Syscall(SysGetrandom, (nint)buffer, length, flags, 0, 0, 0);

    /// <summary>Review 4.12: getrandom refuses unknown flags and takes its length unsigned, so SIZE_MAX is not EINVAL.</summary>
    [Fact]
    public void GetrandomChecksFlagsAndTakesTheLengthUnsigned()
    {
        const int NonBlock = 1, Random = 2, Insecure = 4;
        byte* buffer = (byte*)NativeMemory.Alloc(32 << 20);
        try
        {
            Assert.Equal(16, Getrandom(buffer, 16, 0));
            Assert.Equal(16, Getrandom(buffer, 16, NonBlock | Random));
            Assert.Equal(16, Getrandom(buffer, 16, Insecure));
            Assert.Equal(-EINVAL, Getrandom(buffer, 16, 8));
            Assert.Equal(-EINVAL, Getrandom(buffer, 16, Random | Insecure));
            // One call returns at most 33554431 bytes, as getrandom(2) documents.
            Assert.Equal(33554431, Getrandom(buffer, -1, 0));
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }
}
