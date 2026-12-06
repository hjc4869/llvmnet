using System.Runtime.InteropServices;

namespace LlvmNet.Runtime;

/// <summary>
/// Storage for scoped allocas (BE-17): the allocas of functions that use llvm.stacksave and llvm.stackrestore (C
/// variable-length arrays) or setjmp, which localloc cannot hold because its memory lasts until the method returns.
/// Each thread bumps a pointer through chunks of native memory. A function saves the top on entry and restores it on
/// every exit, stackrestore and longjmp restore an earlier top, so the arena unwinds as a native stack does. A mark is
/// an address in a chunk, or 0 before the thread's first allocation, so outer frames' marks stay valid while inner
/// frames add chunks. The thread's first chunk stays until the thread ends (<see cref="ReleaseThread"/>), and a thread
/// that ends without it (a native thread that entered through a callback, a thread-pool thread that called an exported
/// function) leaves its chunks to its finalizable <see cref="Owner"/>.
/// </summary>
public static unsafe class StackMemory
{
    private const nuint ChunkSize = 64 << 10;
    /// <summary>
    /// Bytes allocated past a chunk's end. A mark at a chunk's end (the chunk was full) and a mark at another chunk's
    /// start (that chunk was empty) would be the same address if an allocator placed the two blocks back to back, as
    /// tcmalloc and jemalloc's slabs do; then restoring the empty chunk's start stayed in the full one. With the gap no
    /// block starts where a chunk ends, so a mark belongs to one chunk.
    /// </summary>
    private const nuint Gap = 16;

    /// <summary>A block of arena memory; the current chunk is the newest, and older ones follow Previous.</summary>
    private sealed class Chunk(nint start, nuint size, Chunk? previous)
    {
        internal readonly nint Start = start;
        internal readonly nint End = start + (nint)size;
        internal readonly Chunk? Previous = previous;
        internal bool Contains(nint mark) => (nuint)(mark - Start) <= (nuint)(End - Start);
    }

    /// <summary>
    /// The thread's chunks as the GC sees them: thread statics are dropped when their thread ends, and then the
    /// finalizer frees the chunks. Only the slow paths (growing, unwinding chunks) update it.
    /// </summary>
    private sealed class Owner
    {
        internal Chunk? Current;
        internal nint Spare;            // one released chunk of ChunkSize, kept for the next growth
        ~Owner() => Free(Current, Spare);
    }

    [ThreadStatic] private static Chunk? current;
    [ThreadStatic] private static nint top;
    [ThreadStatic] private static Owner? owner;
    private static long liveChunks;

    /// <summary>The chunks allocated and not yet freed, in every thread (for tests).</summary>
    internal static long LiveChunks => Interlocked.Read(ref liveChunks);

    /// <summary>The current top of the thread's arena, for a later <see cref="Restore"/>.</summary>
    public static nint Save() => top;

    /// <summary><paramref name="size"/> bytes at the top of the arena; the caller aligns within them.</summary>
    public static nint Allocate(nuint size)
    {
        nint start = top;
        if (current is not null && (nuint)(current.End - start) >= size)
        {
            top = start + (nint)size;
            return start;
        }
        return Grow(size);
    }

    private static nint Grow(nuint size)
    {
        nuint length = Math.Max(ChunkSize, size);
        Owner state = owner ??= new Owner();
        nint memory;
        if (length == ChunkSize && state.Spare != 0)
        {
            memory = state.Spare;
            state.Spare = 0;
        }
        else
        {
            memory = (nint)NativeMemory.Alloc(length + Gap);
            Interlocked.Increment(ref liveChunks);
        }
        state.Current = current = new Chunk(memory, length, current);
        top = memory + (nint)size;
        return memory;
    }

    /// <summary>Releases everything allocated after the mark, including whole chunks newer than the one holding it.</summary>
    public static void Restore(nint mark)
    {
        if (current is not null && current.Contains(mark))
        {
            top = mark;
            return;
        }
        Unwind(mark);
    }

    private static void Unwind(nint mark)
    {
        while (current is not null && !current.Contains(mark))
        {
            if (current.Previous is null)
            {
                // A mark of 0 was taken before the first chunk existed; the first chunk is kept, empty.
                if (mark != 0) throw new InvalidOperationException("Invalid stack restore position.");
                top = current.Start;
                return;
            }
            Release(current);
            owner!.Current = current = current.Previous;
        }
        if (current is null && mark != 0) throw new InvalidOperationException("Invalid stack restore position.");
        top = mark;
    }

    private static void Release(Chunk chunk)
    {
        if (owner!.Spare == 0 && chunk.End - chunk.Start == (nint)ChunkSize) owner.Spare = chunk.Start;
        else FreeChunk(chunk.Start);
    }

    private static void FreeChunk(nint memory)
    {
        NativeMemory.Free((void*)memory);
        Interlocked.Decrement(ref liveChunks);
    }

    private static void Free(Chunk? chunks, nint spare)
    {
        for (Chunk? chunk = chunks; chunk is not null; chunk = chunk.Previous) FreeChunk(chunk.Start);
        if (spare != 0) FreeChunk(spare);
    }

    /// <summary>
    /// Frees the thread's chunks when it ends (HostThreads.Clone, SystemThreads.Start, ProcessRuntime.Cleanup) rather than
    /// when the GC finalizes its owner.
    /// </summary>
    public static void ReleaseThread()
    {
        if (owner is not null)
        {
            Free(owner.Current, owner.Spare);
            owner.Current = null;
            owner.Spare = 0;
        }
        current = null;
        top = 0;
    }
}
