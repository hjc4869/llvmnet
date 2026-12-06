using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LlvmNet.Runtime;

public static unsafe class SystemAbi
{
    private static readonly ConcurrentDictionary<string, Lazy<nint>> libraries = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Library, string Name), nint> symbols = new();
    private static readonly ConcurrentDictionary<nint, nint> variadicCallbacks = new();
    private static readonly ConcurrentDictionary<nint, nint> managedCallbacks = new();
    private static readonly ConcurrentDictionary<nint, byte> nativeVariadicFunctions = new();
    public static nint RegisterNativeVariadic(nint pointer)
    {
        nativeVariadicFunctions.TryAdd(pointer, 0);
        return pointer;
    }
    public static int IsNativeVariadic(nint pointer) => nativeVariadicFunctions.ContainsKey(pointer) ? 1 : 0;
    public static nint RegisterCallback(nint identity, nint target)
    {
        if (managedCallbacks.GetOrAdd(identity, target) != target)
            throw new InvalidOperationException("Conflicting managed callback identity.");
        return identity;
    }
    public static nint ResolveCallback(nint identity) => managedCallbacks.GetValueOrDefault(identity);
    public static nint RegisterVariadicCallback(nint identity, nint target)
    {
        if (variadicCallbacks.GetOrAdd(identity, target) != target)
            throw new InvalidOperationException("Conflicting variadic callback identity.");
        return identity;
    }
    public static nint ResolveVariadicCallback(nint identity)
    {
        if (!variadicCallbacks.TryGetValue(identity, out nint target))
            throw new NotSupportedException("Indirect native variadic calls are not supported; compile the callback to bitcode.");
        return target;
    }

    /// <summary>
    /// A native library's export (system mode): looked up once, since emitted code asks again each time it takes the
    /// address of a native variadic function. Each library is loaded once, so a race does not leave an extra reference.
    /// </summary>
    public static nint Symbol(string library, string name)
    {
        if (symbols.TryGetValue((library, name), out nint address)) return address;
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("This assembly targets the Linux x86-64 native system ABI.");
        nint handle = libraries.GetOrAdd(library, static library => new Lazy<nint>(() => NativeLibrary.Load(library))).Value;
        address = NativeLibrary.GetExport(handle, name);
        symbols.TryAdd((library, name), address);
        return address;
    }

    /// <summary>
    /// <see cref="Symbol(string, string)"/> kept in a static field of the caller, for the runtime's calls on hot paths
    /// (sigsetjmp's and siglongjmp's signal mask, llvm.get.rounding): after the first, a field read.
    /// </summary>
    internal static nint Symbol(ref nint cache, string library, string name)
    {
        nint address = Volatile.Read(ref cache);
        if (address == 0) Volatile.Write(ref cache, address = Symbol(library, name));
        return address;
    }

    public static void Flush()
    {
        var fflush = (delegate* unmanaged[Cdecl]<nint, int>)Symbol("libc.so.6", "fflush");
        fflush(0);
    }
    public static void DebugTrap()
    {
        var raise = (delegate* unmanaged[Cdecl]<int, int>)Symbol("libc.so.6", "raise");
        raise(5);
    }
}
