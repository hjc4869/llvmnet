using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>Threads as the host layer provides them for musl (LC-34): what a cloned thread starts with.</summary>
public sealed unsafe class HostThreadsTests
{
    private const long SysRtSigprocmask = 14;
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
}
