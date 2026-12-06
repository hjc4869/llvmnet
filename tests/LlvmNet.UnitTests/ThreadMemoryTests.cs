using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

/// <summary>Per-thread native memory: the scoped-alloca arena (StackMemory) and thread_local storage (ThreadStorage).</summary>
public sealed unsafe class ThreadMemoryTests
{
    [Fact]
    public void ThreadThatEndsWithoutReleasingLeavesItsMemoryToTheFinalizer()
    {
        // Review 2.6: a thread that never calls ReleaseThread or Release (a native thread that entered through a callback,
        // a thread-pool thread calling an exported function) must not leak its chunks and thread_local blocks.
        Collect();
        long chunks = StackMemory.LiveChunks, blocks = ThreadStorage.LiveBlocks;
        var thread = new Thread(() =>
        {
            StackMemory.Allocate(100);
            StackMemory.Allocate(200 << 10);
            ThreadStorage.Allocate(64, 16);
        });
        thread.Start();
        thread.Join();
        Assert.Equal(chunks + 2, StackMemory.LiveChunks);
        Assert.Equal(blocks + 1, ThreadStorage.LiveBlocks);
        Collect();
        Assert.Equal(chunks, StackMemory.LiveChunks);
        Assert.Equal(blocks, ThreadStorage.LiveBlocks);
    }

    [Fact]
    public void SystemThreadReleasesItsArenaWhenItEnds()
    {
        // Review 1.63: SystemThreads.Start released thread_local storage but not the StackMemory arena of a pthread
        // that used a VLA, setjmp or musttail.
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        long chunks = StackMemory.LiveChunks, blocks = ThreadStorage.LiveBlocks;
        nint thread;
        Assert.Equal(0, SystemThreads.Create((nint)(&thread), 0, (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&Routine, 0));
        var join = (delegate* unmanaged[Cdecl]<nint, nint, int>)SystemAbi.Symbol("libc.so.6", "pthread_join");
        Assert.Equal(0, join(thread, 0));
        Assert.Equal(chunks, StackMemory.LiveChunks);
        Assert.Equal(blocks, ThreadStorage.LiveBlocks);
    }

    [Fact]
    public void RestoringTheStartOfAnEmptyChunkReturnsToIt()
    {
        // Review 1.64: with an allocator that puts blocks back to back (tcmalloc, jemalloc's slabs), a new chunk can end
        // where the empty chunk holding a mark starts. The mark must then name the older chunk, or the arena stays in
        // the full new chunk and grows on every later allocation. glibc's block headers keep blocks apart, so this
        // reproduces only under such an allocator (LD_PRELOAD=libtcmalloc_minimal.so.4 dotnet test).
        long grown = 0;
        var thread = new Thread(() =>
        {
            nint below = (nint)NativeMemory.Alloc(64 << 10);    // a block of the chunk size that the next chunk reuses
            nint mark = StackMemory.Allocate(0);                // the thread's first chunk, empty: the mark is its start
            NativeMemory.Free((void*)below);
            StackMemory.Allocate(100);
            StackMemory.Allocate(65500);                        // does not fit: a second chunk, maybe right below the first
            StackMemory.Restore(mark);
            long chunks = StackMemory.LiveChunks;
            for (int index = 0; index < 4; index++)
            {
                nint saved = StackMemory.Save();
                StackMemory.Allocate(16);
                StackMemory.Restore(saved);
            }
            grown = StackMemory.LiveChunks - chunks;
            StackMemory.ReleaseThread();
        });
        thread.Start();
        thread.Join();
        Assert.Equal(0, grown);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Routine(nint argument)
    {
        StackMemory.Allocate(1000);
        ThreadStorage.Allocate(64, 16);
        return 0;
    }

    private static void Collect()
    {
        for (int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
