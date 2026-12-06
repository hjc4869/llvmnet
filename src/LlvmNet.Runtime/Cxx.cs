using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace LlvmNet.Runtime;

public sealed class CxxException : Exception
{
    public nint Object { get; }
    public nint TypeInfo { get; }
    public nint Destructor { get; }
    public nint Handle { get; }
    internal int CatchDepth;
    internal bool Rethrown;
    internal nint CaughtObject;
    internal CxxException Primary { get; }
    internal int References = 1;

    internal CxxException(nint value, nint typeInfo, nint destructor, bool raised = true) : base($"C++ exception: {Cxx.TypeName(typeInfo)}")
    {
        Object = value;
        CaughtObject = value;
        TypeInfo = typeInfo;
        Destructor = destructor;
        Primary = this;
        References = raised ? 1 : 0;
        Handle = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        if (raised) Cxx.ExceptionCreated();
    }

    internal CxxException(CxxException original) : base(original.Message)
    {
        Primary = original.Primary;
        Interlocked.Increment(ref Primary.References);
        Object = Primary.Object;
        CaughtObject = Object;
        TypeInfo = Primary.TypeInfo;
        Destructor = Primary.Destructor;
        Handle = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        Cxx.ExceptionCreated();
    }
}

public static unsafe class Cxx
{
    private static readonly ConcurrentDictionary<string, nint> typeGlobals = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<nint, object> guards = [];
    private static readonly ConcurrentDictionary<nint, CxxException> initializedExceptions = [];
    private static readonly Dictionary<nint, int> typeIds = [];
    private static readonly nint defaultTerminate = SystemAbi.RegisterCallback((nint)(delegate* unmanaged[Cdecl]<void>)&NativeDefaultTerminate, (nint)(delegate* managed<void>)&DefaultTerminate);
    private static nint terminateHandler = defaultTerminate;
    [ThreadStatic] private static Stack<CxxException>? catches;
    [ThreadStatic] private static int uncaughtExceptions;
    // Selectors: 0 is cleanup only, negative a violated exception specification and 1 a catch (...); type ids follow.
    private static int nextTypeId = 1;

    internal static void ExceptionCreated() => uncaughtExceptions++;
    [CExport("_ZSt18uncaught_exceptionv"), CExport("__cxa_uncaught_exception")]
    public static int UncaughtException() => uncaughtExceptions != 0 ? 1 : 0;
    [CExport("_ZSt19uncaught_exceptionsv"), CExport("_ZNSt3__119uncaught_exceptionsEv")]
    public static int UncaughtExceptions() => uncaughtExceptions;

    public static bool HasGlobal(string name) => name.StartsWith("_ZTI", StringComparison.Ordinal) || name.StartsWith("_ZTVN10__cxxabiv1", StringComparison.Ordinal) || name is "__dso_handle" or "_ZSt7nothrow" or "_ZNSt3__17nothrowE";
    /// <summary>
    /// The bridge's definition of a C++ runtime global (system mode): a type_info placeholder, a type_info vtable, the
    /// nothrow tag, __dso_handle. Created under a lock, so two threads asking for a new one at once do not both allocate.
    /// </summary>
    public static nint Global(string name)
    {
        if (typeGlobals.TryGetValue(name, out nint address)) return address;
        lock (typeGlobals)
            return typeGlobals.TryGetValue(name, out address) ? address : typeGlobals[name] = CreateGlobal(name);
    }
    private static nint CreateGlobal(string name)
    {
        nint address = Memory.Allocate(128, 8);
        if (name.StartsWith("_ZTI", StringComparison.Ordinal))
        {
            *(nint*)(address + 8) = Marshal.StringToCoTaskMemUTF8(name[4..]);
            if (StandardExceptions.Classes.TryGetValue(name[4..], out var standard))
            {
                *(nint*)address = Global(standard.Base is null ? "_ZTVN10__cxxabiv117__class_type_infoE" : "_ZTVN10__cxxabiv120__si_class_type_infoE") + 16;
                if (standard.Base is not null) *(nint*)(address + 16) = Global("_ZTI" + standard.Base);
            }
        }
        return address;
    }

    /// <summary>
    /// The standard exceptions the bridge throws in system mode, where no C++ runtime defines them unless the libstdc++
    /// archive is linked: the placeholders of their type_info link their bases, so a handler of std::exception or
    /// std::logic_error catches them, and an object has a vtable whose what() returns libstdc++'s text (the message,
    /// for std::length_error) at offset 8.
    /// </summary>
    private static class StandardExceptions
    {
        internal static readonly Dictionary<string, (string? Base, string What)> Classes = new(StringComparer.Ordinal)
        {
            ["St9exception"] = (null, "std::exception"),
            ["St9bad_alloc"] = ("St9exception", "std::bad_alloc"),
            ["St20bad_array_new_length"] = ("St9bad_alloc", "std::bad_array_new_length"),
            ["St8bad_cast"] = ("St9exception", "std::bad_cast"),
            ["St10bad_typeid"] = ("St9exception", "std::bad_typeid"),
            ["St11logic_error"] = ("St9exception", "std::logic_error"),
            ["St12length_error"] = ("St11logic_error", "std::length_error"),
        };
        private static readonly Dictionary<string, (nint Vtable, nint What)> types = new(StringComparer.Ordinal);
        private static readonly nint destructor = SystemAbi.RegisterCallback((nint)(delegate* unmanaged[Cdecl]<nint, void>)&NativeDestroy, (nint)(delegate* managed<nint, void>)&Destroy);
        private static readonly nint what = SystemAbi.RegisterCallback((nint)(delegate* unmanaged[Cdecl]<nint, nint>)&NativeText, (nint)(delegate* managed<nint, nint>)&Text);

        internal static void Throw(string type, nint message = 0)
        {
            (nint vtable, nint text) = Type(type);
            nint value = AllocateException(2 * sizeof(nint));
            *(nint*)value = vtable;
            *(nint*)(value + sizeof(nint)) = message != 0 ? message : text;
            Cxx.Throw(value, Global("_ZTI" + type), 0);
        }

        private static (nint Vtable, nint What) Type(string type)
        {
            lock (types)
            {
                if (types.TryGetValue(type, out var known)) return known;
                // offset to top, type_info, the complete and deleting destructors, what().
                nint slots = Memory.AllocateGlobal(5 * sizeof(nint), 16);
                ((nint*)slots)[1] = Global("_ZTI" + type);
                ((nint*)slots)[2] = destructor;
                ((nint*)slots)[3] = destructor;
                ((nint*)slots)[4] = what;
                return types[type] = (slots + 2 * sizeof(nint), Marshal.StringToCoTaskMemUTF8(Classes[type].What));
            }
        }

        private static void Destroy(nint value) { }
        private static nint Text(nint value) => *(nint*)(value + sizeof(nint));
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void NativeDestroy(nint value) => Destroy(value);
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static nint NativeText(nint value) => Text(value);
    }
    public static string TypeName(nint typeInfo) => typeInfo == 0 ? "unknown" : CString.Text(*(nint*)(typeInfo + 8));
    public static int TypeId(nint typeInfo)
    {
        lock (typeIds)
        {
            if (!typeIds.TryGetValue(typeInfo, out int identifier))
                typeIds[typeInfo] = identifier = ++nextTypeId;
            return identifier;
        }
    }
    private static bool SameType(nint actual, nint requested)
    {
        if (actual == requested)
            return true;
        if (actual == 0 || requested == 0)
            return false;
        return TypeName(actual) == TypeName(requested);
    }
    /// <summary>
    /// The subobjects of type <paramref name="requested"/> in an object of type <paramref name="actual"/> at
    /// <paramref name="value"/>, each with whether a path of public bases reaches it. Private and protected bases count
    /// towards ambiguity, as [class.member.lookup] counts them. Without an object (<paramref name="hasObject"/> false, a
    /// thrown null pointer) a virtual base's offset cannot be read, so a subobject is known by the virtual base it lies in
    /// and its offset there, and its address is 0.
    /// </summary>
    private static List<(nint Address, bool Public)> Bases(nint actual, nint value, nint requested, bool hasObject = true)
    {
        Dictionary<(nint Type, nint Root, nint Offset), bool> visited = [];
        Dictionary<(nint Root, nint Offset), (nint Address, bool Public)> found = [];
        Visit(actual, value, 0, 0, true);
        return [.. found.Values];

        void Visit(nint type, nint instance, nint root, nint offset, bool reachable)
        {
            if (type == 0) return;
            (nint Root, nint Offset) key = hasObject ? (0, instance) : (root, offset);
            if (visited.TryGetValue((type, key.Root, key.Offset), out bool wasPublic) && (wasPublic || !reachable)) return;
            visited[(type, key.Root, key.Offset)] = reachable;
            if (SameType(type, requested))
                found[key] = (hasObject ? instance : 0, reachable || found.TryGetValue(key, out var earlier) && earlier.Public);
            nint vtable = *(nint*)type;
            if (vtable == Global("_ZTVN10__cxxabiv120__si_class_type_infoE") + 16)
                Visit(*(nint*)(type + 16), instance, root, offset, reachable);
            else if (vtable == Global("_ZTVN10__cxxabiv121__vmi_class_type_infoE") + 16)
            {
                int count = *(int*)(type + 20);
                if (count is < 0 or > 1024) throw new InvalidOperationException("Invalid C++ RTTI base count.");
                for (int index = 0; index < count; index++)
                {
                    nint entry = type + 24 + index * 16;
                    nint baseType = *(nint*)entry;
                    long flags = *(long*)(entry + 8);
                    bool publicBase = reachable && (flags & 2) != 0;
                    long baseOffset = flags >> 8;
                    if ((flags & 1) == 0)
                        Visit(baseType, instance + (nint)baseOffset, root, offset + (nint)baseOffset, publicBase);
                    else
                        Visit(baseType, hasObject ? instance + (nint)(*(long*)(*(nint*)instance + (nint)baseOffset)) : 0, baseType, 0, publicBase);
                }
            }
        }
    }

    /// <summary>The unique subobject of type <paramref name="requested"/>, when it is unambiguous and public.</summary>
    private static bool UniquePublicBase(List<(nint Address, bool Public)> matches, out nint address)
    {
        bool unique = matches.Count == 1 && matches[0].Public;
        address = unique ? matches[0].Address : 0;
        return unique;
    }
    /// <summary>libc++abi's __llvmnet_cxx_can_catch, registered by portable images; system mode walks the RTTI with Bases.</summary>
    private static nint catchMatcher;
    public static void UseCatchMatcher(nint matcher) => catchMatcher = matcher;

    /// <summary>Whether a handler for <paramref name="clause"/> accepts the exception, and the object it then receives.</summary>
    private static bool CanCatch(CxxException exception, nint clause, out nint adjusted)
    {
        if (catchMatcher != 0)
        {
            nint value = exception.Object;
            bool caught = ((delegate* managed<nint, nint, nint, int>)catchMatcher)(clause, exception.TypeInfo, (nint)(&value)) != 0;
            adjusted = value;
            return caught;
        }
        string thrownName = TypeName(exception.TypeInfo), caughtName = TypeName(clause);
        if (thrownName is "Dn" && caughtName.StartsWith('P'))
        {
            // std::nullptr_t converts to every pointer type; the handler receives a null pointer.
            adjusted = 0;
            return true;
        }
        if (thrownName.StartsWith('P') && caughtName.StartsWith('P'))
            return CanCatchPointer(exception, clause, thrownName, caughtName, out adjusted);
        return UniquePublicBase(Bases(exception.TypeInfo, exception.Object, clause), out adjusted);
    }

    /// <summary>System mode's pointer handlers, decided from the mangled names because the bridge's placeholders for
    /// fundamental pointer types carry nothing else. The handler receives the pointer value and accepts the same pointee,
    /// <c>void</c> for an object pointee, a pointee with const and volatile added as a qualification conversion allows
    /// ([conv.qual], at every level), or an unambiguous public base of a class pointee, also for a null pointer.</summary>
    private static bool CanCatchPointer(CxxException exception, nint clause, string thrownName, string caughtName, out nint adjusted)
    {
        nint value = *(nint*)exception.Object;
        (string thrownPointee, string thrownQualifiers) = Pointee(thrownName);
        (string caughtPointee, string caughtQualifiers) = Pointee(caughtName);
        adjusted = value;
        if (thrownQualifiers.Any(qualifier => !caughtQualifiers.Contains(qualifier))) return false;
        if (thrownPointee == caughtPointee) return true;
        if (caughtPointee == "v") return !IsFunction(thrownPointee);
        if (caughtPointee.StartsWith('P')) return caughtQualifiers.Contains('K') && CanCatchNested(thrownPointee, caughtPointee);
        nint pointerType = Global("_ZTVN10__cxxabiv119__pointer_type_infoE") + 16;
        if (*(nint*)exception.TypeInfo != pointerType || *(nint*)clause != pointerType) return false;
        return UniquePublicBase(Bases(*(nint*)(exception.TypeInfo + 24), value, *(nint*)(clause + 24), hasObject: value != 0), out adjusted);

        // A pointer nested in the handler's pointee: qualifiers may be added at a level only when every level above it,
        // which the caller checked, is const.
        static bool CanCatchNested(string thrown, string caught)
        {
            if (!thrown.StartsWith('P')) return false;
            (string thrownPointee, string thrownQualifiers) = Pointee(thrown);
            (string caughtPointee, string caughtQualifiers) = Pointee(caught);
            if (thrownQualifiers.Any(qualifier => !caughtQualifiers.Contains(qualifier))) return false;
            if (thrownPointee == caughtPointee) return true;
            return caughtQualifiers.Contains('K') && caughtPointee.StartsWith('P') && CanCatchNested(thrownPointee, caughtPointee);
        }

        static (string Pointee, string Qualifiers) Pointee(string name)
        {
            int start = 1;
            while (start < name.Length && name[start] is 'r' or 'V' or 'K') start++;
            return (name[start..], name[1..start]);
        }

        static bool IsFunction(string type) => type.StartsWith('F') || type.StartsWith("Do", StringComparison.Ordinal) ||
            type.StartsWith("DO", StringComparison.Ordinal) || type.StartsWith("Dw", StringComparison.Ordinal);
    }

    public static int Selector(CxxException exception, nint[] clauses)
    {
        foreach (nint clause in clauses)
        {
            if (clause == 0)
            {
                exception.CaughtObject = exception.Object;
                return 1;
            }
            if (CanCatch(exception, clause, out nint adjusted))
            {
                exception.CaughtObject = adjusted;
                return TypeId(clause);
            }
        }
        return 0;
    }

    public static int Filter(CxxException exception, nint[] allowed)
    {
        foreach (nint type in allowed)
            if (type == 0 || CanCatch(exception, type, out _))
                return 0;
        return -1;
    }

    [CExport("__dynamic_cast")]
    public static nint DynamicCast(nint value, nint sourceType, nint destinationType, long hint)
    {
        if (value == 0) return 0;
        nint vtable = *(nint*)value;
        nint complete = value + (nint)(*(long*)(vtable - 16));
        nint actualType = *(nint*)(vtable - 8);
        // [expr.dynamic.cast]: the one destination object of which the source is a public base subobject; otherwise,
        // when the source is a public base subobject of the complete object, the destination's unambiguous public
        // subobject of it. A base reached only through a private or protected base is not public.
        List<(nint Address, bool Public)> candidates = Bases(actualType, complete, destinationType);
        List<nint> downcasts = candidates.Where(candidate => Bases(destinationType, candidate.Address, sourceType)
            .Any(source => source.Address == value && source.Public)).Select(candidate => candidate.Address).ToList();
        if (downcasts.Count == 1) return downcasts[0];
        if (downcasts.Count == 0 && UniquePublicBase(candidates, out nint crossCast) &&
            Bases(actualType, complete, sourceType).Any(source => source.Address == value && source.Public))
            return crossCast;
        return 0;
    }

    /// <summary>
    /// System mode's operator new (libc++abi's in portable mode), as libstdc++'s: while the allocation fails, call the
    /// new_handler, and throw std::bad_alloc when there is none. A size_t above LONG_MAX arrives negative and fails.
    /// </summary>
    [CExport("_Znwm"), CExport("_Znam")]
    public static nint New(long size)
    {
        nint pointer;
        while ((pointer = CString.Malloc(size)) == 0) CallNewHandler();
        return pointer;
    }
    [CExport("_ZdlPv"), CExport("_ZdaPv")]
    public static void Delete(nint pointer) => CString.Free(pointer);
    /// <summary>The nothrow forms call the throwing one and return null for any exception, as libstdc++'s do.</summary>
    [CExport("_ZnwmRKSt9nothrow_t"), CExport("_ZnamRKSt9nothrow_t")]
    public static nint NothrowNew(long size, nint tag)
    {
        try { return New(size); }
        catch (CxxException exception)
        {
            BeginCatch(exception.Handle);
            EndCatch();
            return 0;
        }
    }
    [CExport("_ZdlPvRKSt9nothrow_t"), CExport("_ZdaPvRKSt9nothrow_t")]
    public static void NothrowDelete(nint pointer, nint tag) => Delete(pointer);
    [CExport("_ZdlPvm"), CExport("_ZdaPvm")]
    public static void SizedDelete(nint pointer, long size) => Delete(pointer);
    [CExport("_ZnwmSt11align_val_t"), CExport("_ZnamSt11align_val_t")]
    public static nint AlignedNew(long size, long alignment)
    {
        if (alignment <= 0 || alignment > int.MaxValue || (alignment & (alignment - 1)) != 0) BadAlloc();
        nint pointer;
        while ((pointer = Memory.TryAllocate(size, (int)alignment)) == 0) CallNewHandler();
        return pointer;
    }
    private static void CallNewHandler()
    {
        nint handler = GetNewHandler();
        if (handler == 0) BadAlloc();
        InvokeCallback(handler);
    }
    [CExport("_ZdlPvSt11align_val_t"), CExport("_ZdaPvSt11align_val_t")]
    public static void AlignedDelete(nint pointer, long alignment) => NativeMemory.AlignedFree((void*)pointer);
    [CExport("_ZdlPvmSt11align_val_t"), CExport("_ZdaPvmSt11align_val_t")]
    public static void AlignedSizedDelete(nint pointer, long size, long alignment) => AlignedDelete(pointer, alignment);

    // libc++abi's exception_ptr ABI, which libc++ uses: an exception_ptr holds the thrown object pointer.
    private static readonly ConcurrentDictionary<nint, CxxException> primaries = new();
    private static nint newHandler;

    private static CxxException Primary(nint value)
    {
        if (primaries.TryGetValue(value, out CxxException? primary)) return primary;
        if (initializedExceptions.TryRemove(value, out CxxException? initialized)) return primaries.GetOrAdd(value, initialized);
        throw new InvalidOperationException("Unknown C++ exception object in exception_ptr.");
    }

    [CExport("__cxa_uncaught_exceptions")]
    public static int UncaughtExceptionCount() => uncaughtExceptions;
    [CExport("__cxa_current_primary_exception")]
    public static nint CurrentPrimaryException()
    {
        CxxException? exception = catches is not null && catches.TryPeek(out CxxException? current) ? current.Primary : null;
        if (exception is null) return 0;
        Interlocked.Increment(ref exception.References);
        primaries.TryAdd(exception.Object, exception);
        return exception.Object;
    }
    [CExport("__cxa_increment_exception_refcount")]
    public static void IncrementExceptionReference(nint value)
    {
        if (value != 0) Interlocked.Increment(ref Primary(value).References);
    }
    [CExport("__cxa_decrement_exception_refcount")]
    public static void DecrementExceptionReference(nint value)
    {
        if (value != 0) ReleaseException(Primary(value));
    }
    [CExport("__cxa_rethrow_primary_exception")]
    public static void RethrowPrimaryException(nint value)
    {
        if (value != 0) throw new CxxException(Primary(value));
    }
    [CExport("_ZSt15set_new_handlerPFvvE")]
    public static nint SetNewHandler(nint handler) => Interlocked.Exchange(ref newHandler, handler);
    [CExport("_ZSt15get_new_handlerv")]
    public static nint GetNewHandler() => Volatile.Read(ref newHandler);

    [CExport("__cxa_allocate_exception")]
    public static nint AllocateException(long size)
    {
        nint pointer = CString.Calloc(1, size);
        if (pointer == 0)
            throw new OutOfMemoryException();
        return pointer;
    }
    [CExport("__cxa_free_exception")]
    public static void FreeException(nint pointer)
    {
        if (initializedExceptions.TryRemove(pointer, out CxxException? initialized))
            GCHandle.FromIntPtr(initialized.Handle).Free();
        CString.Free(pointer);
    }
    [CExport("__cxa_init_primary_exception")]
    public static nint InitializePrimaryException(nint value, nint typeInfo, nint destructor)
    {
        var exception = new CxxException(value, typeInfo, destructor, false);
        if (!initializedExceptions.TryAdd(value, exception))
        {
            GCHandle.FromIntPtr(exception.Handle).Free();
            throw new InvalidOperationException("C++ exception was already initialized.");
        }
        return exception.Handle;
    }
    [CExport("_ZNSt15__exception_ptr13exception_ptrC1EPv"), CExport("_ZNSt15__exception_ptr13exception_ptrC2EPv")]
    public static void ConstructExceptionPointer(nint pointer, nint value)
    {
        if (value == 0) { *(nint*)pointer = 0; return; }
        if (!initializedExceptions.TryRemove(value, out CxxException? exception))
            throw new InvalidOperationException("C++ exception_ptr requires an initialized primary exception.");
        Interlocked.Increment(ref exception.References);
        *(nint*)pointer = exception.Handle;
    }
    [CExport("__cxa_throw")]
    public static void Throw(nint value, nint typeInfo, nint destructor)
    {
        if (initializedExceptions.TryRemove(value, out CxxException? exception))
        {
            exception.References = 1;
            ExceptionCreated();
            throw exception;
        }
        throw new CxxException(value, typeInfo, destructor);
    }
    [CExport("__cxa_get_exception_ptr")]
    public static nint GetExceptionPointer(nint handle) => ((CxxException)GCHandle.FromIntPtr(handle).Target!).CaughtObject;
    [CExport("_ZNSt15__exception_ptr13exception_ptr9_M_addrefEv")]
    public static void ExceptionPointerAddRef(nint pointer)
    {
        nint handle = *(nint*)pointer;
        if (handle != 0)
            Interlocked.Increment(ref ((CxxException)GCHandle.FromIntPtr(handle).Target!).Primary.References);
    }
    [CExport("_ZNSt15__exception_ptr13exception_ptr10_M_releaseEv")]
    public static void ExceptionPointerRelease(nint pointer)
    {
        nint handle = *(nint*)pointer;
        if (handle != 0) ReleaseException((CxxException)GCHandle.FromIntPtr(handle).Target!);
    }
    [CExport("_ZSt17current_exceptionv")]
    public static void CurrentException(nint result)
    {
        CxxException? exception = catches is not null && catches.TryPeek(out CxxException? current) ? current.Primary : null;
        *(nint*)result = exception?.Handle ?? 0;
        if (exception is not null) Interlocked.Increment(ref exception.References);
    }
    [CExport("_ZSt17rethrow_exceptionNSt15__exception_ptr13exception_ptrE")]
    public static void RethrowExceptionPointer(nint pointer)
    {
        nint handle = *(nint*)pointer;
        if (handle == 0) throw new InvalidOperationException("Cannot rethrow an empty C++ exception_ptr.");
        throw new CxxException((CxxException)GCHandle.FromIntPtr(handle).Target!);
    }
    /// <summary>The type of an exception_ptr's exception, or null for an empty one (which libstdc++ does not check).</summary>
    [CExport("_ZNKSt15__exception_ptr13exception_ptr20__cxa_exception_typeEv")]
    public static nint ExceptionPointerType(nint pointer)
    {
        nint handle = *(nint*)pointer;
        return handle == 0 ? 0 : ((CxxException)GCHandle.FromIntPtr(handle).Target!).TypeInfo;
    }

    private static void ReleaseException(CxxException exception)
    {
        CxxException primary = exception.Primary;
        if (Interlocked.Decrement(ref primary.References) != 0) return;
        primaries.TryRemove(primary.Object, out _);
        try
        {
            if (primary.Destructor != 0) InvokeDestructor(primary.Destructor, primary.Object);
        }
        finally
        {
            FreeException(primary.Object);
            GCHandle.FromIntPtr(primary.Handle).Free();
        }
    }

    [CExport("__cxa_begin_catch")]
    public static nint BeginCatch(nint handle)
    {
        CxxException exception = (CxxException)GCHandle.FromIntPtr(handle).Target!;
        if (exception.CatchDepth == 0 || exception.Rethrown) uncaughtExceptions--;
        exception.CatchDepth++;
        exception.Rethrown = false;
        (catches ??= []).Push(exception);
        return exception.CaughtObject;
    }
    [CExport("__cxa_end_catch")]
    public static void EndCatch()
    {
        CxxException exception = catches!.Pop();
        if (--exception.CatchDepth == 0 && !exception.Rethrown)
        {
            if (exception.Primary != exception) GCHandle.FromIntPtr(exception.Handle).Free();
            ReleaseException(exception);
        }
    }
    [CExport("__cxa_rethrow")]
    public static void Rethrow()
    {
        // A throw; with no exception being handled calls std::terminate ([except.throw]).
        CxxException? exception = null;
        if (catches is null || !catches.TryPeek(out exception)) Terminate();
        uncaughtExceptions++;
        exception.Rethrown = true;
        throw exception;
    }
    [CExport("_Unwind_Resume")]
    public static void Resume(nint handle)
    {
        CxxException exception = (CxxException)GCHandle.FromIntPtr(handle).Target!;
        ExceptionDispatchInfo.Capture(exception).Throw();
    }
    /// <summary>An exception that a dynamic exception specification does not allow: std::unexpected's default, std::terminate, with the exception current.</summary>
    [CExport("__cxa_call_unexpected")]
    public static void Unexpected(nint handle)
    {
        BeginCatch(handle);
        Terminate();
    }
    [CExport("__clang_call_terminate")]
    public static void CallTerminate(nint handle)
    {
        BeginCatch(handle);
        Terminate();
    }
    [CExport("_ZSt13set_terminatePFvvE"), CExport("_ZNSt3__113set_terminateEPFvvE")]
    public static nint SetTerminate(nint handler) => Interlocked.Exchange(ref terminateHandler, handler == 0 ? defaultTerminate : handler);
    [CExport("_ZSt13get_terminatev"), CExport("_ZNSt3__113get_terminateEv")]
    public static nint GetTerminate() => Volatile.Read(ref terminateHandler);
    [CExport("__cxa_pure_virtual"), CExport("_ZSt9terminatev"), CExport("_ZNSt3__19terminateEv")]
    [DoesNotReturn]
    public static void Terminate()
    {
        try { InvokeCallback(GetTerminate()); }
        catch (Exception exception) { Environment.FailFast("C++ terminate handler threw an exception.", exception); }
        Environment.FailFast("C++ terminate handler returned.");
    }
    private static void DefaultTerminate() => Environment.FailFast("C++ terminate called.");
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeDefaultTerminate() => DefaultTerminate();

    /// <summary>
    /// System mode's guards of function-local statics (libc++abi provides them in portable mode). Clang tests the guard's
    /// first byte with an acquire load before it calls here, so the release stores it with release semantics after the
    /// initializer's stores. A thread initializing a static holds its gate; a gate leaves the table once its static is
    /// initialized, because later calls see the byte and never need it. Initialization that re-enters its own static on
    /// the same thread is undefined behavior ([stmt.dcl]); like libc++abi, the runtime reports it and terminates.
    /// </summary>
    [CExport("__cxa_guard_acquire")]
    public static int GuardAcquire(nint guard)
    {
        if (Volatile.Read(ref *(byte*)guard) != 0) return 0;
        object gate = guards.GetOrAdd(guard, static _ => new object());
        if (Monitor.IsEntered(gate)) RecursiveInitialization();
        Monitor.Enter(gate);
        if (Volatile.Read(ref *(byte*)guard) == 0) return 1;
        Monitor.Exit(gate);
        guards.TryRemove(KeyValuePair.Create(guard, gate));
        return 0;
    }
    [CExport("__cxa_guard_release")]
    public static void GuardRelease(nint guard)
    {
        object gate = guards[guard];
        Volatile.Write(ref *(byte*)guard, 1);
        guards.TryRemove(KeyValuePair.Create(guard, gate));
        Monitor.Exit(gate);
    }
    [CExport("__cxa_guard_abort")]
    public static void GuardAbort(nint guard) => Monitor.Exit(guards[guard]);
    private static void RecursiveInitialization()
    {
        Console.Error.WriteLine("llvmnet: __cxa_guard_acquire detected recursive initialization: do you have a function-local static variable whose initialization depends on that function?");
        Terminate();
    }
    [CExport("__cxa_atexit")]
    public static int AtExit(nint callback, nint argument, nint module)
    {
        ExitHandlers.Register(callback, argument, module, true);
        return 0;
    }
    [CExport("__cxa_finalize")]
    public static void FinalizeModule(nint module) => ExitHandlers.Run(module);

    /// <summary>Calls a <c>void (*)()</c> that translated code installed (a terminate or new handler).</summary>
    private static void InvokeCallback(nint callback)
    {
        nint managed = SystemAbi.ResolveCallback(callback);
        if (managed != 0) ((delegate* managed<void>)managed)();
        else if (AbiContract.SystemCallbacks) ((delegate* unmanaged[Cdecl]<void>)callback)();
        else ((delegate* managed<void>)callback)();
    }

    private static void InvokeDestructor(nint callback, nint argument)
    {
        nint managed = SystemAbi.ResolveCallback(callback);
        if (managed != 0) ((delegate* managed<nint, void>)managed)(argument);
        else if (AbiContract.SystemCallbacks) ((delegate* unmanaged[Cdecl]<nint, void>)callback)(argument);
        else ((delegate* managed<nint, void>)callback)(argument);
    }

    /// <summary>libstdc++'s helper, which its headers call with a string literal; what() returns it.</summary>
    [CExport("_ZSt20__throw_length_errorPKc")]
    public static void LengthError(nint message) => StandardExceptions.Throw("St12length_error", message);
    [CExport("_ZSt17__throw_bad_allocv")]
    public static void BadAlloc() => StandardExceptions.Throw("St9bad_alloc");
    [CExport("_ZSt28__throw_bad_array_new_lengthv")]
    public static void BadArrayLength() => StandardExceptions.Throw("St20bad_array_new_length");
    [CExport("_ZSt21__glibcxx_assert_failPKciS0_S0_")]
    public static void AssertFail(nint file, int line, nint function, nint assertion) => ProcessRuntime.AssertFail(assertion, file, line, function);
    [CExport("_ZSt16__throw_bad_castv"), CExport("__cxa_bad_cast")]
    public static void BadCast() => StandardExceptions.Throw("St8bad_cast");
    [CExport("_ZSt17__throw_bad_typeidv"), CExport("__cxa_bad_typeid")]
    public static void BadTypeid() => StandardExceptions.Throw("St10bad_typeid");
}
