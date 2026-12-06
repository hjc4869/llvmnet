using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LlvmNet.Runtime;

public static unsafe class SystemThreads
{
    private sealed record StartState(nint Routine, nint Argument);
    private static readonly ConcurrentDictionary<int, nint> destructors = [];
    private static readonly nint create = SystemAbi.Symbol("libc.so.6", "pthread_create");
    private static readonly nint keyCreate = SystemAbi.Symbol("libc.so.6", "pthread_key_create");
    private static readonly nint keyDelete = SystemAbi.Symbol("libc.so.6", "pthread_key_delete");
    private static readonly nint getSpecific = SystemAbi.Symbol("libc.so.6", "pthread_getspecific");
    private static readonly nint setSpecific = SystemAbi.Symbol("libc.so.6", "pthread_setspecific");

    public static int Create(nint thread, nint attributes, nint routine, nint argument)
    {
        GCHandle state = GCHandle.Alloc(new StartState(routine, argument));
        int result = ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int>)create)(thread, attributes, (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&Start, GCHandle.ToIntPtr(state));
        if (result != 0) state.Free();
        return result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Start(nint context)
    {
        GCHandle handle = GCHandle.FromIntPtr(context);
        var state = (StartState)handle.Target!;
        handle.Free();
        try
        {
            nint result = ((delegate* unmanaged[Cdecl]<nint, nint>)state.Routine)(state.Argument);
            ThreadStorage.RunDestructors();
            RunKeyDestructors();
            ThreadStorage.Release();
            StackMemory.ReleaseThread();
            return result;
        }
        catch (Exception error)
        {
            Environment.FailFast("An exception escaped a native-ABI pthread callback.", error);
            return 0;
        }
    }

    /// <summary>
    /// The key destructors glibc's start_thread runs after the thread_local ones: rounds over the keys with a destructor,
    /// each destructor called with the thread's value of its key after the value is cleared, until a round calls none or
    /// after PTHREAD_DESTRUCTOR_ITERATIONS (4) rounds. A key's destructor is read when its turn comes, so one that an
    /// earlier destructor deleted is not called, and a key created in its place under the same number gets its own.
    /// </summary>
    private static void RunKeyDestructors()
    {
        for (int iteration = 0; iteration < 4 && !destructors.IsEmpty; iteration++)
        {
            bool called = false;
            foreach (KeyValuePair<int, nint> entry in destructors)
            {
                nint value = ((delegate* unmanaged[Cdecl]<int, nint>)getSpecific)(entry.Key);
                if (value == 0 || !destructors.TryGetValue(entry.Key, out nint destructor)) continue;
                ((delegate* unmanaged[Cdecl]<int, nint, int>)setSpecific)(entry.Key, 0);
                ((delegate* unmanaged[Cdecl]<nint, void>)destructor)(value);
                called = true;
            }
            if (!called) return;
        }
    }

    /// <summary>pthread_key_create: glibc keeps the key, and the destructor stays here for <see cref="RunKeyDestructors"/>
    /// (only a key that has one: a key without stays out of every thread's rounds).</summary>
    public static int KeyCreate(nint key, nint destructor)
    {
        int result = ((delegate* unmanaged[Cdecl]<nint, nint, int>)keyCreate)(key, 0);
        if (result != 0) return result;
        if (destructor != 0) destructors[*(int*)key] = destructor;
        else destructors.TryRemove(*(int*)key, out _);
        return result;
    }

    public static int KeyDelete(int key)
    {
        int result = ((delegate* unmanaged[Cdecl]<int, int>)keyDelete)(key);
        if (result == 0) destructors.TryRemove(key, out _);
        return result;
    }
}
