using System.Runtime.InteropServices;

namespace LlvmNet.Runtime;

/// <summary>
/// Storage of LLVM thread_local globals, allocated per thread on first use, and the thread's C++ thread_local destructors.
/// <see cref="Release"/> frees a thread's blocks when it ends; a thread that ends without it leaves them to the finalizer
/// of its <see cref="Blocks"/>, which the GC finds once the thread's statics are gone (as StackMemory's owner).
/// </summary>
public static unsafe class ThreadStorage
{
    private sealed class Blocks
    {
        internal readonly List<nint> Pointers = [];
        ~Blocks() => FreeAll(Pointers);
    }

    [ThreadStatic] private static Blocks? allocations;
    [ThreadStatic] private static Stack<(nint Callback, nint Argument)>? destructors;
    private static long liveBlocks;

    /// <summary>The blocks allocated and not yet freed, in every thread (for tests).</summary>
    internal static long LiveBlocks => Interlocked.Read(ref liveBlocks);

    public static nint Allocate(long size, int alignment)
    {
        nint pointer = Memory.Allocate(size, alignment);
        try { (allocations ??= new Blocks()).Pointers.Add(pointer); }
        catch { NativeMemory.AlignedFree((void*)pointer); throw; }
        Interlocked.Increment(ref liveBlocks);
        return pointer;
    }

    [CExport("__cxa_thread_atexit"), CExport("__cxa_thread_atexit_impl")]
    public static int AtExit(nint callback, nint argument, nint module)
    {
        (destructors ??= []).Push((callback, argument));
        return 0;
    }

    public static void RunDestructors()
    {
        while (destructors is not null && destructors.TryPop(out var destructor))
        {
            nint managed = SystemAbi.ResolveCallback(destructor.Callback);
            if (managed != 0) ((delegate* managed<nint, void>)managed)(destructor.Argument);
            else if (AbiContract.SystemCallbacks) ((delegate* unmanaged[Cdecl]<nint, void>)destructor.Callback)(destructor.Argument);
            else ((delegate* managed<nint, void>)destructor.Callback)(destructor.Argument);
        }
    }

    public static void Release()
    {
        if (allocations is not null) FreeAll(allocations.Pointers);
    }

    private static void FreeAll(List<nint> pointers)
    {
        foreach (nint pointer in pointers) NativeMemory.AlignedFree((void*)pointer);
        Interlocked.Add(ref liveBlocks, -pointers.Count);
        pointers.Clear();
    }
}
