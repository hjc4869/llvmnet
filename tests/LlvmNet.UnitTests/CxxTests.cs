using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed unsafe class CxxTests
{
    private static ConcurrentDictionary<nint, object> Guards =>
        (ConcurrentDictionary<nint, object>)typeof(Cxx).GetField("guards", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void GuardsInitializeOnceAcrossThreadsAndLeaveTheTable()
    {
        // Review 1.56 and 2.6: one thread runs the initializer while the others wait, and an initialized static's gate
        // does not stay in the table.
        nint guard = (nint)NativeMemory.AllocZeroed(8);
        try
        {
            int initializations = 0, waiting = 0;
            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                if (Cxx.GuardAcquire(guard) == 0) return;
                Interlocked.Increment(ref initializations);
                SpinWait.SpinUntil(() => Volatile.Read(ref waiting) > 0, 200);
                Cxx.GuardRelease(guard);
            })).ToList();
            threads.ForEach(thread => thread.Start());
            Interlocked.Increment(ref waiting);
            threads.ForEach(thread => thread.Join());
            Assert.Equal(1, initializations);
            Assert.Equal(1, *(byte*)guard);
            Assert.False(Guards.ContainsKey(guard));
            Assert.Equal(0, Cxx.GuardAcquire(guard));
            Assert.False(Guards.ContainsKey(guard));
        }
        finally { NativeMemory.Free((void*)guard); }
    }

    [Fact]
    public void SizesAboveLongMaxFailInsteadOfAllocatingOneByte()
    {
        // Review 1.62: operator new(SIZE_MAX / 2 + 1, align_val_t{64}) arrives as a negative long.
        Assert.Equal(0, Memory.TryAllocate(long.MinValue, 64));
        Assert.Throws<OutOfMemoryException>(() => Memory.Allocate(-1, 8));
        CxxException error = Assert.Throws<CxxException>(() => Cxx.AlignedNew(long.MinValue, 64));
        Assert.Equal("St9bad_alloc", Cxx.TypeName(error.TypeInfo));
        Cxx.BeginCatch(error.Handle);
        Cxx.EndCatch();
        Assert.Equal(0, Cxx.NothrowNew(-1, 0));
    }

    [Fact]
    public void AbortedGuardLetsTheNextCallerInitialize()
    {
        nint guard = (nint)NativeMemory.AllocZeroed(8);
        try
        {
            Assert.Equal(1, Cxx.GuardAcquire(guard));
            Cxx.GuardAbort(guard);
            Assert.Equal(0, *(byte*)guard);
            int acquired = 0;
            var other = new Thread(() =>
            {
                acquired = Cxx.GuardAcquire(guard);
                if (acquired == 1) Cxx.GuardRelease(guard);
            });
            other.Start();
            other.Join();
            Assert.Equal(1, acquired);
            Assert.Equal(1, *(byte*)guard);
            Assert.False(Guards.ContainsKey(guard));
        }
        finally { NativeMemory.Free((void*)guard); }
    }
}
