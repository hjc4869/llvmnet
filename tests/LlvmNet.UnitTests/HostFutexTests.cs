using System.Diagnostics;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>
/// futex(2) as the host layer implements it for musl (PF-02): the value check, timeouts, wake counts, bitsets and
/// requeue, through the system-call entry point musl uses.
/// </summary>
public sealed unsafe class HostFutexTests : IDisposable
{
    private const long SysFutex = 202;
    private const int Wait = 0, Wake = 1, CompareRequeue = 4, LockPi = 6, UnlockPi = 7, WaitBitset = 9, WakeBitset = 10, Private = 128;
    private const int FutexWaiters = unchecked((int)0x80000000), TidMask = 0x3fffffff;
    private const long EAGAIN = 11, ETIMEDOUT = 110;
    private readonly int* words = (int*)NativeMemory.AllocZeroed(2, sizeof(int));

    public void Dispose() => NativeMemory.Free(words);

    private static long Futex(int* word, int operation, long value, long timeout = 0, int* second = null, int value3 = 0) =>
        HostSyscalls.Syscall(SysFutex, (nint)word, operation | Private, value, timeout, (nint)second, value3);

    private readonly long[] results = new long[8];

    /// <summary>Starts threads that wait on the word, and returns once all of them are queued.</summary>
    private Thread[] StartWaiters(int* word, int count, int operation = Wait, int bitset = 0)
    {
        nint address = (nint)word;
        Array.Fill(results, -1);
        Thread[] threads = Enumerable.Range(0, count).Select(index => new Thread(() =>
            results[index] = HostSyscalls.Syscall(SysFutex, address, operation | Private, 0, 0, 0, bitset))).ToArray();
        foreach (Thread thread in threads) thread.Start();
        var clock = Stopwatch.StartNew();
        while (HostSyscalls.QueuedFutexWaiters(address) < count)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "waiters did not queue");
            Thread.Sleep(1);
        }
        return threads;
    }

    /// <summary>Every waiter returns 0: it was woken, not timed out or refused.</summary>
    private void Join(Thread[] threads)
    {
        foreach (Thread thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.All(results.Take(threads.Length), result => Assert.Equal(0, result));
    }

    [Fact]
    public void WaitReturnsEagainWhenTheWordDiffers()
    {
        words[0] = 1;
        Assert.Equal(-EAGAIN, Futex(words, Wait, 0));
    }

    [Fact]
    public void TimedWaitLastsAtLeastItsTimeout()
    {
        long* timeout = stackalloc long[2] { 0, 30_000_000 };
        var clock = Stopwatch.StartNew();
        Assert.Equal(-ETIMEDOUT, Futex(words, Wait, 0, (long)timeout));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(30));
        Assert.Equal(0, HostSyscalls.QueuedFutexWaiters((nint)words));
    }

    [Fact]
    public void WakeCountsTheWaitersItWoke()
    {
        Assert.Equal(0, Futex(words, Wake, 1));
        Thread[] threads = StartWaiters(words, 3);
        Assert.Equal(2, Futex(words, Wake, 2));
        Assert.Equal(1, Futex(words, Wake, int.MaxValue));
        Join(threads);
    }

    [Fact]
    public void WakeBitsetWakesOnlyMatchingWaiters()
    {
        Thread[] threads = StartWaiters(words, 1, WaitBitset, 0b01);
        Assert.Equal(0, Futex(words, WakeBitset, int.MaxValue, value3: 0b10));
        Assert.Equal(1, Futex(words, WakeBitset, int.MaxValue, value3: 0b11));
        Join(threads);
    }

    [Fact]
    public void CompareRequeueMovesWaitersToTheSecondWord()
    {
        Thread[] threads = StartWaiters(words, 2);
        Assert.Equal(-EAGAIN, Futex(words, CompareRequeue, 0, 2, words + 1, value3: 5));
        Assert.Equal(2, Futex(words, CompareRequeue, 0, 2, words + 1, value3: 0));
        Assert.Equal(0, Futex(words, Wake, int.MaxValue));
        Assert.Equal(2, Futex(words + 1, Wake, int.MaxValue));
        Join(threads);
    }

    /// <summary>
    /// Review 1.69 (LC-34): with two threads waiting for a priority-inheritance futex, the one an unlock wakes takes the
    /// word with FUTEX_WAITERS still set, so its own unlock enters the host again and wakes the other; musl releases a
    /// word without FUTEX_WAITERS in user space, which used to strand the second waiter. The per-futex state is gone
    /// once no thread uses it (review 2.6).
    /// </summary>
    [Fact]
    public void PriorityInheritanceUnlockWakesEveryWaiterInTurn()
    {
        nint address = (nint)words;
        Assert.Equal(0, Futex(words, LockPi, 0));
        int owner = words[0];
        long[] locked = [-1, -1];
        int[] flagged = new int[2];
        Thread[] threads = Enumerable.Range(0, 2).Select(index => new Thread(() =>
        {
            locked[index] = HostSyscalls.Syscall(SysFutex, address, LockPi | Private, 0, 0, 0, 0);
            int word = Volatile.Read(ref *(int*)address);
            flagged[index] = word & FutexWaiters;
            // musl's unlock: a compare-and-swap to 0 unless FUTEX_WAITERS is set, else FUTEX_UNLOCK_PI.
            if (Interlocked.CompareExchange(ref *(int*)address, 0, word & TidMask) != (word & TidMask))
                HostSyscalls.Syscall(SysFutex, address, UnlockPi | Private, 0, 0, 0, 0);
        })).ToArray();
        foreach (Thread thread in threads) thread.Start();
        var clock = Stopwatch.StartNew();
        while (HostSyscalls.PriorityFutexWaiters(address) < 2)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "waiters did not block");
            Thread.Sleep(1);
        }
        Assert.Equal(owner | FutexWaiters, words[0]);
        Assert.Equal(0, Futex(words, UnlockPi, 0));
        foreach (Thread thread in threads) Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "a waiter was not woken");
        Assert.Equal([0, 0], locked);
        Assert.Equal(1, flagged.Count(flag => flag != 0));
        Assert.Equal(0, words[0]);
        Assert.Equal(0, HostSyscalls.PriorityFutexesInUse);
    }

    private static ManualResetEventSlim? clonedWaiterEvent;

    /// <summary>A cloned thread's body: one futex wait that times out, which gives the thread its waiter and event.</summary>
    private static int WaitOnce(nint word)
    {
        long* timeout = stackalloc long[2] { 0, 1_000_000 };
        HostSyscalls.Syscall(SysFutex, word, Wait | Private, 0, (nint)timeout, 0, 0);
        clonedWaiterEvent = HostSyscalls.FutexWaiterEvent;
        return 0;
    }

    /// <summary>Review 2.6 (LC-34): a thread that musl's pthread_create started disposes its futex wait event when it exits.</summary>
    [Fact]
    public void ClonedThreadDisposesItsFutexEventOnExit()
    {
        const int ChildClearTid = 0x200000;
        words[1] = 1;
        delegate* managed<nint, int> body = &WaitOnce;
        int tid = HostSyscalls.Clone((nint)body, (nint)words, ChildClearTid, 0, 0, (nint)(words + 1), 0);
        Assert.True(tid > 0);
        var clock = Stopwatch.StartNew();
        while (Volatile.Read(ref words[1]) != 0)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "the cloned thread did not exit");
            Thread.Sleep(1);
        }
        // The child-tid word is cleared just before the thread releases its resources.
        while (clonedWaiterEvent is { } waiter && !IsDisposed(waiter) && clock.Elapsed < TimeSpan.FromSeconds(30)) Thread.Sleep(1);
        Assert.NotNull(clonedWaiterEvent);
        Assert.True(IsDisposed(clonedWaiterEvent));
    }

    private static bool IsDisposed(ManualResetEventSlim waiter)
    {
        try { _ = waiter.WaitHandle; return false; }
        catch (ObjectDisposedException) { return true; }
    }
}
