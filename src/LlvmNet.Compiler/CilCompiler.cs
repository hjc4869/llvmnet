using System.Reflection;
using System.Buffers.Binary;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using LlvmNet.Runtime;
using System.Runtime.InteropServices;

namespace LlvmNet;

internal sealed class CilCompiler(CompilerOptions options)
{
    internal readonly Dictionary<nint, MethodInfo> Methods = [];
    internal readonly Dictionary<nint, FieldBuilder> Globals = [];
    internal readonly Dictionary<nint, MethodBuilder> ThreadGlobals = [];
    /// <summary>Functions whose address the module takes: the pointer value (identity) and the method it calls.</summary>
    internal readonly Dictionary<nint, (MethodInfo Identity, MethodInfo Target)> AddressTaken = [];
    private KernelStubs? kernelStubs;
    internal TypeSystem Types { get; private set; } = null!;
    /// <summary>Whether the image has vector code that computes on lanes (VectorEmitter.Legalize), for which NativeAOT
    /// targets x86-64-v2 on x64: at ILC's baseline, generic Vector128 operations are compiled for SSE2 (SV-05).</summary>
    internal bool HasVectorCode { get; private set; }
    internal TypeBuilder Program { get; private set; } = null!;
    // The CLR limits how many fields one type may have, so static fields beyond this many per type go to further
    // internal holder classes.
    private const int FieldsPerType = 32768;
    // The C library's functions whose child process goes on running translated code (HostInterop.Adapter).
    private static readonly string[] ForkingFunctions = ["fork", "vfork", "_Fork", "forkpty", "daemon"];
    private readonly List<TypeBuilder> fieldHolders = [];
    private int fieldsInHolder;
    // The CLR also refuses a type with more than 65,535 methods (Clang has about 146,000 functions), so internal
    // methods beyond this many (translated functions, thread-local getters, system mode's host wrappers and callback
    // entry points) go to further internal classes, also named Program (in namespaces LlvmNet.Methods<n>). Exports and
    // the entry methods stay on Program, whose type initializer every entry into the image runs first, and take its room
    // first (ProgramMethods); the methods are internal rather than private so they can call one another across these
    // classes. A library with more exports than Program holds spreads them over Program and up to 255 further public
    // classes by a hash of each export's name (ExportClassIndex, BE-50).
    private const int MethodsPerType = 32768;
    private const int MethodsInType = 65535;
    private const int ExportClasses = 256;
    private readonly List<TypeBuilder> methodHolders = [];
    private int methodsInHolder;
    private int programMethods;
    // Program01 to ProgramFF by their index, in a library whose exports do not fit Program; null in any other image.
    private TypeBuilder?[]? exportClasses;
    internal HostInterop? Host { get; private set; }
    internal bool TrapMissingArguments => options.TrapMissingArguments;
    internal bool CheckIndirectCalls => options.CheckIndirectCalls;
    /// <summary>Whether the image is compiled by NativeAOT (--nativeaot or --aot-project) rather than run by the JIT.</summary>
    internal bool NativeAot => options.NativeAot;
    internal void Warning(string message) => options.Warnings?.Warning(null, message);

    /// <summary>CIL-level signature text used by --check-indirect-calls; calli compatibility is decided at this level.</summary>
    internal static string CilSignature(Type returnType, IEnumerable<Type> parameters) =>
        $"{CilName(returnType)}({string.Join(",", parameters.Select(CilName))})";

    /// <summary>A type's name with its generic arguments, so that Vector128&lt;float&gt; and Vector128&lt;long&gt; differ (BE-49).</summary>
    private static string CilName(Type type) => type.IsGenericType
        ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(",", type.GetGenericArguments().Select(CilName))}>" : type.Name;
    private readonly Dictionary<nint, FieldBuilder> constants = [];
    private ILGenerator? constantInitializer;
    private readonly List<(MethodBuilder Method, int Offset, Type ReturnType, Type[] Parameters)> indirectCalls = [];
    private TypeBuilder? calliHelper;
    private readonly Dictionary<string, MethodBuilder> calliStubs = [];
    private readonly HashSet<string> managedImports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MethodInfo> runtimeExports = typeof(Memory).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
        .SelectMany(method => method.GetCustomAttributes<CExportAttribute>().Select(attribute => (attribute.Name, Method: method)))
        .ToDictionary(item => item.Name, item => item.Method, StringComparer.Ordinal);

    private readonly Dictionary<nint, bool> undefinedWeak = [];
    /// <summary>The NativeExtension subclass of each linked extension, which the image initializer registers.</summary>
    private readonly List<ConstructorInfo> extensionProviders = [];
    private MethodBuilder constructors = null!;
    // A NativeAOT image's initializer, which its entry point calls (EmitInitializer); null where Program's type initializer runs it.
    private MethodBuilder? initializer;
    private nint libcMain;
    private nint libcFinalizer;
    // __llvmnet_libc_init of a library that embeds the C library (--embed-libc), which its type initializer calls.
    private nint libcInit;
    private readonly Dictionary<nint, MethodBuilder> exportWrappers = [];

    private static readonly Lazy<HashSet<string>> FrameworkAssemblyNames = new(() =>
        ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => Path.GetDirectoryName(path) == Path.GetDirectoryName(typeof(object).Assembly.Location))
            .Select(Path.GetFileNameWithoutExtension).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase));

    internal bool IsManagedImport(string name) => managedImports.Contains(name);

    /// <summary>
    /// In portable mode, where musl, libc++ and flang-rt are linked as bitcode, only the host interface, the C++ exception
    /// bridge (the CLR unwinds), non-local jumps, SIMD128 helpers and managed references resolve to managed code.
    /// </summary>
    private bool MuslVisible(string name, MethodInfo method)
    {
        Type owner = method.DeclaringType!;
        if (owner == typeof(HostSyscalls) || owner == typeof(NonLocalJumps) || owner == typeof(Simd128) || owner == typeof(NativeExtensions))
            return true;
        if (owner != typeof(Cxx)) return managedImports.Contains(name);
        // The bridge handles throwing, catching and termination (docs/dev/cxx-eh-bridge.md); libc++abi and musl supply
        // the rest of the C++ ABI, such as guards, atexit and the bad_cast/bad_typeid helpers.
        return name is "_Unwind_Resume" or "__clang_call_terminate" or "__cxa_call_unexpected" ||
            name.StartsWith("__cxa_", StringComparison.Ordinal) && name is not ("__cxa_atexit" or "__cxa_finalize" or "__cxa_thread_atexit" or
                "__cxa_thread_atexit_impl" or "__cxa_guard_acquire" or "__cxa_guard_release" or "__cxa_guard_abort" or
                "__cxa_bad_cast" or "__cxa_bad_typeid" or "__cxa_throw_bad_array_new_length") ||
            name.Contains("terminate", StringComparison.Ordinal) || name.Contains("uncaught_exception", StringComparison.Ordinal) ||
            name.Contains("new_handler", StringComparison.Ordinal);
    }

    /// <summary>Follows global aliases to the global value or constant expression they name (opaque pointers need no casts).</summary>
    internal static nint ResolveAlias(nint value)
    {
        for (int depth = 0; depth < 64 && Llvm.LLVMIsAGlobalAlias(value) != 0; depth++)
            value = Llvm.LLVMAliasGetAliasee(value);
        return value;
    }

    /// <summary>
    /// True for an extern_weak declaration that nothing in the link, the runtime or (in system mode) the
    /// native libraries defines. Its address is null, as with an undefined weak symbol in an ELF link.
    /// </summary>
    internal bool IsUndefinedWeak(nint value)
    {
        if (undefinedWeak.TryGetValue(value, out bool cached)) return cached;
        bool result = false;
        if (Llvm.LLVMIsDeclaration(value) != 0 && Llvm.LLVMGetLinkage(value) == Llvm.ExternalWeakLinkage)
        {
            string name = Llvm.Name(value);
            bool function = Llvm.LLVMIsAFunction(value) != 0;
            result = function
                ? !(runtimeExports.TryGetValue(name, out MethodInfo? export) && (options.Runtime != "portable" || MuslVisible(name, export))) &&
                    (Host is null || HostInterop.Adapter(name) is null)
                : !Cxx.HasGlobal(name);
            if (result && Host is not null && !(function && !Host.IsSystem(value)))
            {
                try { Host.LibraryFor(name); result = false; }
                catch (NotSupportedException) { }
            }
        }
        undefinedWeak[value] = result;
        return result;
    }

    /// <summary>
    /// Describes the managed implementation of a declaration when its signature differs from a call site's: a system-mode
    /// adapter, a runtime export, or the setjmp family, which only a direct call with its arguments reaches. Null when the
    /// declaration has no managed implementation or the signatures agree.
    /// </summary>
    internal string? ManagedContradiction(nint function, nint signature)
    {
        string name = Llvm.Name(function);
        if (IsSetJump(function)) return $"{name} with its jump buffer";
        if (Host is not null && Host.IsSystem(function)) return null;
        MethodInfo? adapter = Host is not null ? HostInterop.Adapter(name) : null;
        MethodInfo? method = adapter
            ?? (runtimeExports.TryGetValue(name, out MethodInfo? export) && (options.Runtime != "portable" || MuslVisible(name, export)) ? export : null);
        if (method is null || (adapter is not null ? AdapterSignature(method, signature) : RuntimeSignature(method, signature))) return null;
        Type[] parameters = method.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
        return $"{method.DeclaringType!.Name}.{method.Name} {CilSignature(method.ReturnType, parameters)}";
    }

    /// <summary>Whether a system-mode adapter takes and returns the CIL types of the LLVM function type, exactly.</summary>
    private bool AdapterSignature(MethodInfo adapter, nint signature) => Types.Return(Llvm.LLVMGetReturnType(signature)) == adapter.ReturnType &&
        Types.Parameters(signature).SequenceEqual(adapter.GetParameters().Select(parameter => parameter.ParameterType));

    /// <summary>
    /// Whether a runtime export, or an export of a library the program references, takes and returns the CIL types of the
    /// LLVM function type, or vectors that a call reinterprets (<see cref="Reinterpretable"/>). Such a method returns a
    /// vector as its CIL vector type, not as the bytes translated functions return one as (TypeSystem.Return).
    /// </summary>
    private bool RuntimeSignature(MethodInfo method, nint signature)
    {
        Type[] parameters = Types.Parameters(signature);
        ParameterInfo[] actual = method.GetParameters();
        return Reinterpretable(Types.Map(Llvm.LLVMGetReturnType(signature)), method.ReturnType) && parameters.Length == actual.Length &&
            parameters.Zip(actual, (value, parameter) => Reinterpretable(value, parameter.ParameterType)).All(match => match);
    }

    internal static bool IsSetJump(nint function) => Llvm.LLVMIsAFunction(function) != 0 && Llvm.LLVMIsDeclaration(function) != 0 &&
        Llvm.Name(function) is "setjmp" or "_setjmp" or "sigsetjmp" or "__sigsetjmp";

    /// <summary>
    /// An indirect call to a translated function's managed entry point, with the arguments and then the target on the
    /// stack. As NativeAOT, a calli tests its target for a fat function pointer (a shared generic method with its
    /// instantiation argument) before the call, `test reg, 2` and a branch, unless the method holding the calli is of a
    /// class named RawCalliHelper, the class library's way of calling targets that cannot be fat (ILC's
    /// Compilation.IsFatPointerCandidate). Translated code only calls ldftn addresses of methods that are not generic, so
    /// with <paramref name="stub"/> a NativeAOT image calls the target through an inlined method of such a class instead
    /// (PF-27). A later ILC without that exception would test the target again, which costs only the test.
    /// </summary>
    internal void ManagedCalli(ILGenerator il, MethodBuilder method, Type returnType, Type[] parameters, bool tail = false, bool stub = false)
    {
        if (options.CheckIndirectCalls)
        {
            il.Emit(OpCodes.Ldstr, CilSignature(returnType, parameters));
            il.Emit(OpCodes.Call, typeof(IndirectCalls).GetMethod(nameof(IndirectCalls.Check))!);
        }
        if (stub && !tail && options.NativeAot)
        {
            il.Emit(OpCodes.Call, CalliStub(returnType, parameters));
            return;
        }
        if (tail) il.Emit(OpCodes.Tailcall);
        Calli(il, method, returnType, parameters);
    }

    /// <summary>The RawCalliHelper method that calls its last argument with the others (ManagedCalli), one per signature.</summary>
    private MethodBuilder CalliStub(Type returnType, Type[] parameters)
    {
        string key = $"{returnType.FullName}({string.Join(",", parameters.Select(parameter => parameter.FullName))})";
        if (calliStubs.TryGetValue(key, out MethodBuilder? stub)) return stub;
        calliHelper ??= ((ModuleBuilder)Program.Module).DefineType("LlvmNet.RawCalliHelper", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed);
        stub = calliHelper.DefineMethod($"Call{calliStubs.Count}", MethodAttributes.Assembly | MethodAttributes.Static, returnType, [.. parameters, typeof(nint)]);
        stub.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        ILGenerator il = stub.GetILGenerator();
        for (int index = 0; index <= parameters.Length; index++) il.Emit(OpCodes.Ldarg, checked((short)index));
        Calli(il, stub, returnType, parameters);
        il.Emit(OpCodes.Ret);
        calliStubs[key] = stub;
        return stub;
    }

    private void Calli(ILGenerator il, MethodBuilder method, Type returnType, Type[] parameters)
    {
        if (NativeScalar(returnType) && parameters.All(NativeScalar))
        {
            il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, returnType, parameters, null);
            return;
        }
        indirectCalls.Add((method, il.ILOffset, returnType, parameters));
        il.EmitCalli(OpCodes.Calli, CallingConventions.Standard, returnType == typeof(void) ? typeof(void) : typeof(nint),
            parameters.Select(_ => typeof(nint)).ToArray(), null);
    }

    private List<(MethodBuilder Method, int Offset, int Token)> FinalizeIndirectSignatures(MetadataBuilder metadata)
    {
        List<(MethodBuilder Method, int Offset, int Token)> fixups = [];
        foreach (var call in indirectCalls)
        {
            SignatureHelper signature = SignatureHelper.GetMethodSigHelper(Program.Module, CallingConventions.Standard, call.ReturnType);
            signature.AddArguments(call.Parameters, null, null);
            StandaloneSignatureHandle handle = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(signature.GetSignature()));
            fixups.Add((call.Method, call.Offset, MetadataTokens.GetToken(handle)));
        }
        return fixups;
    }

    private static unsafe void FinalizeIndirectCalls(byte[] image, List<(MethodBuilder Method, int Offset, int Token)> fixups)
    {
        if (fixups.Count == 0) return;
        using var stream = new MemoryStream(image, false);
        using var reader = new PEReader(stream);
        MetadataReader metadata = reader.GetMetadataReader();
        foreach (var call in fixups)
        {
            MethodDefinition definition = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(call.Method.MetadataToken));
            MethodBodyBlock body = reader.GetMethodBody(definition.RelativeVirtualAddress);
            PEMemoryBlock section = reader.GetSectionData(definition.RelativeVirtualAddress);
            int headerSize = checked((int)(body.GetILReader().StartPointer - section.Pointer));
            if (!reader.PEHeaders.TryGetDirectoryOffset(new DirectoryEntry(definition.RelativeVirtualAddress, 1), out int methodOffset))
                throw new InvalidOperationException("Cannot locate the indirect-call method body.");
            int offset = checked(methodOffset + headerSize + call.Offset);
            if (image[offset] != unchecked((byte)OpCodes.Calli.Value))
                throw new InvalidOperationException("Indirect-call metadata fixup does not point at calli.");
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset + 1, 4), call.Token);
        }
    }

    /// <summary>
    /// Marks the translated methods past RyuJIT's IL, block or local thresholds AggressiveOptimization (JP-05). The
    /// tiered JIT compiles such a method with minimal optimization at its first call, then again for tier 1, where the
    /// recompilation falls back to MinOpts too and the runtime discards it (TieredCompilationManager); with the flag it
    /// is compiled once. Methods past only the instruction or reference thresholds stay unmarked: a tier-0 compilation
    /// that switches to full optimization does not see those two counts (LimitsReport), and the flag would make such a
    /// method MinOpts code (ffmpeg's ff_h264_filter_mb). The flag is set in the serialized MethodDef rows, as the counts
    /// come from the finished IL. NativeAOT compiles every method fully regardless.
    /// </summary>
    private static void CompileOnce(byte[] image, HashSet<string> translated)
    {
        var offsets = new List<int>();
        using (var stream = new MemoryStream(image, false))
        using (var reader = new PEReader(stream))
        {
            MetadataReader metadata = reader.GetMetadataReader();
            int table = reader.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.MethodDef);
            int rowSize = metadata.GetTableRowSize(TableIndex.MethodDef);
            foreach ((int token, (string name, LimitsReport.Counts counts)) in LimitsReport.Measure(reader))
                if (counts.Always && translated.Contains(name))
                    // A MethodDef row starts with its 4-byte RVA, then the 2-byte implementation flags.
                    offsets.Add(table + (MetadataTokens.GetRowNumber(MetadataTokens.EntityHandle(token)) - 1) * rowSize + 4);
        }
        foreach (int offset in offsets)
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset, 2),
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(offset, 2)) | (ushort)MethodImplAttributes.AggressiveOptimization));
    }

    /// <summary>
    /// Replaces the random module version ID and the time-based PE timestamp with values derived from a
    /// SHA-256 of the image (with those fields zeroed), so identical inputs produce identical assemblies.
    /// </summary>
    private static void MakeDeterministic(byte[] image)
    {
        int mvidOffset, stampOffset;
        Guid mvid;
        using (var stream = new MemoryStream(image, false))
        using (var reader = new PEReader(stream))
        {
            MetadataReader metadata = reader.GetMetadataReader();
            GuidHandle handle = metadata.GetModuleDefinition().Mvid;
            mvid = metadata.GetGuid(handle);
            mvidOffset = reader.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Guid) +
                (MetadataTokens.GetHeapOffset(handle) - 1) * 16;
            stampOffset = reader.PEHeaders.CoffHeaderStartOffset + 4;
        }
        if (!image.AsSpan(mvidOffset, 16).SequenceEqual(mvid.ToByteArray()))
            throw new InvalidOperationException("Cannot locate the module version ID for deterministic output.");
        image.AsSpan(mvidOffset, 16).Clear();
        image.AsSpan(stampOffset, 4).Clear();
        byte[] hash = System.Security.Cryptography.SHA256.HashData(image);
        hash.AsSpan(0, 16).CopyTo(image.AsSpan(mvidOffset, 16));
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(stampOffset, 4), BinaryPrimitives.ReadInt32LittleEndian(hash.AsSpan(16)) & int.MaxValue);
    }

    internal MethodInfo ResolveFunction(nint function)
    {
        if (Methods.TryGetValue(function, out MethodInfo? method))
            return method;
        string name = Llvm.Name(function);
        if (IsSetJump(function))
            throw new NotSupportedException($"{name} requires a direct call in a translated function.");
        nint signature = Llvm.LLVMGlobalGetValueType(function);
        if (Host is not null && Host.IsSystem(function))
            return Host.Resolve(function);
        if (Host is not null && HostInterop.Adapter(name) is MethodInfo adapter)
        {
            if (!AdapterSignature(adapter, signature))
                throw new NotSupportedException($"System runtime adapter ABI mismatch for {name}");
            Methods[function] = adapter;
            return adapter;
        }
        if (name == "__llvmnet_run_constructors")
            return Methods[function] = constructors;
        if (Host is null && kernelStubs?.Stub(function) is MethodInfo kernel)
            return Methods[function] = kernel;
        if (!runtimeExports.TryGetValue(name, out method) || options.Runtime == "portable" && !MuslVisible(name, method))
            throw new NotSupportedException($"Unresolved function: {name}");
        if (!RuntimeSignature(method, signature))
            throw new NotSupportedException($"Runtime ABI mismatch for {name}: {Llvm.PrintType(signature)}");
        Methods[function] = method;
        return method;
    }

    /// <summary>
    /// Whether a value of CIL type <paramref name="value"/> passes as <paramref name="parameter"/> of a runtime method:
    /// the same type, or vectors of the same width with other lanes, which a call reinterprets (Vector128.As) as C's
    /// header types do for the SIMD128 helpers, whose LLVM type is whatever vector the header declares.
    /// </summary>
    internal static bool Reinterpretable(Type value, Type parameter) => value == parameter ||
        value.IsGenericType && parameter.IsGenericType && value.GetGenericTypeDefinition() == parameter.GetGenericTypeDefinition() &&
        value.GetGenericTypeDefinition() is Type definition && (definition == typeof(System.Runtime.Intrinsics.Vector128<>) || definition == typeof(System.Runtime.Intrinsics.Vector256<>));

    internal static bool NativeScalar(Type type) => type == typeof(void) || type == typeof(int) || type == typeof(long) || type == typeof(nint) || type == typeof(float) || type == typeof(double);

    internal void Compile(nint module, string output)
    {
        string assemblyName = Path.GetFileNameWithoutExtension(output);
        if (FrameworkAssemblyNames.Value.Contains(assemblyName))
            throw new ArgumentException($"Output name '{Path.GetFileName(output)}' would create assembly '{assemblyName}', which collides with the .NET framework assembly of the same name; choose another output name.");
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        ModuleBuilder cilModule = assembly.DefineDynamicModule("program");
        Program = cilModule.DefineType("Program", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        fieldHolders.Add(Program);
        programMethods = ProgramMethods(module);
        using var types = new TypeSystem(module, cilModule, options.TypedVectors, options.VectorWidth);
        Types = types;
        List<(string Function, string? Reason)> scalarized = [];
        List<(string Function, uint Differences, uint Products, uint Averages)> reductions = [];
        List<(string Function, uint Gathers, uint Loads)> gathered = [];
        if (options.TypedVectors)
        {
            scalarized = VectorEmitter.Legalize(types, module, options.VectorLowering == "auto", options.VectorIdioms, out bool computes, out gathered);
            HasVectorCode = computes;
            foreach ((string function, string? reason) in scalarized)
                if (options.Verbose)
                    Console.Error.WriteLine(reason is null ? $"llvmnet: scalarized {function}, whose vector code moves more lanes than it computes on"
                        : $"llvmnet: scalarized the vector code of {function} ({reason})");
            foreach ((string function, uint count, uint loads) in gathered)
                if (options.Verbose)
                    Console.Error.WriteLine($"llvmnet: {function}: {VectorEmitter.DescribeGathers(count, loads)}");
            if (options.VectorIdioms)
                reductions = VectorEmitter.Idioms(types, module);
            foreach ((string function, uint differences, uint products, uint averages) in reductions)
                if (options.Verbose)
                    Console.Error.WriteLine($"llvmnet: {function}: {VectorEmitter.Describe(differences, products, averages)}");
        }
        constructors = Program.DefineMethod("__llvmnet_run_constructors", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        // In portable mode musl's start object calls main and exit and runs constructors after __init_libc.
        libcMain = Llvm.LLVMGetNamedFunction(module, "__llvmnet_libc_main");
        if (libcMain != 0 && Llvm.LLVMIsDeclaration(libcMain) != 0) libcMain = 0;
        libcFinalizer = Llvm.LLVMGetNamedFunction(module, "__llvmnet_register_finalizer");
        libcInit = options.EmbedLibc ? Llvm.LLVMGetNamedFunction(module, "__llvmnet_libc_init") : 0;
        if (libcInit != 0 && Llvm.LLVMIsDeclaration(libcInit) != 0) libcInit = 0;
        if (options.EmbedLibc && libcInit == 0)
            throw new InvalidOperationException("--embed-libc found no __llvmnet_libc_init in the link: the sysroot's crt1.o predates it; rebuild the sysroot (scripts/build-sysroot.sh).");
        using HostInterop? host = options.Runtime == "system" ? new HostInterop(this, module, output, options) : null;
        Host = host;
        if (options.Simd128)
            foreach (string name in runtimeExports.Keys.Where(name => name.StartsWith("__llvmnet_simd128_", StringComparison.Ordinal)))
                managedImports.Add(name);
        // <llvmnet/ext.h> and <llvmnet/cpu.h> answer from the runtime in both modes, not from a native library in system mode.
        managedImports.UnionWith(["llvmnet_ext_available", "llvmnet_ext_library", "llvmnet_cpu_features", "llvmnet_native_kernels"]);
        ConstructorInfo metadataAttribute = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.abi", options.AbiTag]));
        assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.version", BuildInfo.Version]));
        assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.llvm", Llvm.Version]));
        if (Llvm.IsaLevels(module) is { Length: > 0 } levels)
            assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.isa", levels]));
        foreach (string reference in options.CilReferences)
        {
            Assembly library = Assembly.LoadFrom(reference);
            string? referenceAbi = library.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "llvmnet.abi")?.Value;
            string? referenceVersion = library.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "llvmnet.version")?.Value;
            if (referenceVersion is not null && !BuildInfo.Compatible(referenceVersion))
                throw new InvalidOperationException($"Managed reference {reference} was compiled by llvmnet {referenceVersion}, which is incompatible with {BuildInfo.Version}; recompile it.");
            if (referenceAbi is not null && referenceAbi != options.AbiTag || options.Runtime == "portable" && referenceAbi is null)
                throw new InvalidOperationException($"Managed reference ABI mismatch: {reference}. Portable references must declare the same llvmnet.abi assembly metadata.");
            foreach (Type type in library.GetExportedTypes())
                foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    foreach (CExportAttribute export in method.GetCustomAttributes<CExportAttribute>())
                    {
                        if (!runtimeExports.TryAdd(export.Name, method))
                            throw new InvalidOperationException($"Duplicate managed export {export.Name} in {reference}");
                        managedImports.Add(export.Name);
                    }
        }
        foreach (ExtensionPackage extension in options.Extensions)
            extensionProviders.Add(ExtensionProvider(extension));
        if (options.KernelPackages.Count != 0)
        {
            kernelStubs = new KernelStubs(this, options.KernelPackages);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.kernels",
                string.Join(", ", options.KernelPackages.Select(package => package.Tag))]));
        }
        if (options.Extensions.Count + options.SystemExtensions.Count != 0)
            assembly.SetCustomAttribute(new CustomAttributeBuilder(metadataAttribute, ["llvmnet.extensions",
                string.Join(", ", options.Extensions.Concat(options.SystemExtensions).Select(extension => extension.Tag))]));
        foreach (nint function in Llvm.Functions(module))
        {
            if (Llvm.LLVMIsDeclaration(function) != 0)
                continue;
            nint signature = Llvm.LLVMGlobalGetValueType(function);
            // A library exports its external, default-visibility definitions as public CExport methods (-fvisibility and
            // visibility attributes decide, as for a native library); the rest, and everything in an executable, is private.
            bool exported = options.Library && Llvm.IsExported(function) && (options.EmbeddedExports is null || options.EmbeddedExports.Contains(Llvm.Name(function)));
            // A library that embeds the C library, or whose function returns a vector of at most 16 bytes, exports a
            // wrapper (ExportWrapper) of the function, which the library's own code calls directly; so does a library
            // for an export that its size puts in a class other than Program (BE-50).
            TypeBuilder exportClass = exported ? ExportClass(Llvm.Name(function)) : Program;
            bool wrapped = exported && (options.EmbedLibc || Types.ReturnsBytes(Llvm.LLVMGetReturnType(signature)) || exportClass != Program);
            MethodBuilder method;
            try
            {
                method = (exported && !wrapped ? Program : MethodHolder()).DefineMethod(Llvm.Name(function), (exported && !wrapped ? MethodAttributes.Public : MethodAttributes.Assembly) | MethodAttributes.Static,
                    Types.Return(Llvm.LLVMGetReturnType(signature)), Types.Parameters(signature));
                if (wrapped) exportWrappers[function] = ExportWrapper(exportClass, Llvm.Name(function), function, method);
            }
            catch (Exception error) { throw CompilationError.InFunction(error, function); }
            if (exported) (wrapped ? exportWrappers[function] : method).SetCustomAttribute(new CustomAttributeBuilder(typeof(CExportAttribute).GetConstructor([typeof(string)])!, [Llvm.Name(function)]));
            Methods[function] = method;
        }
        for (nint alias = Llvm.LLVMGetFirstGlobalAlias(module); alias != 0; alias = Llvm.LLVMGetNextGlobalAlias(alias))
        {
            // Library builds export each public alias of a function under its own name too: on the function's export,
            // in its class, or, for a static or hidden function, on a wrapper of the alias's name, in the alias's class
            // (BE-49, BE-50).
            nint aliasee = ResolveAlias(alias);
            if (!options.Library || !Llvm.IsExported(alias) || options.EmbeddedExports is not null && !options.EmbeddedExports.Contains(Llvm.Name(alias)) ||
                !Methods.TryGetValue(aliasee, out MethodInfo? aliased) || aliased is not MethodBuilder builder)
                continue;
            MethodBuilder export = exportWrappers.GetValueOrDefault(aliasee) ?? builder;
            if (!export.IsPublic)
            {
                try { export = ExportWrapper(ExportClass(Llvm.Name(alias)), Llvm.Name(alias), aliasee, builder); }
                catch (Exception error) { throw CompilationError.InFunction(error, aliasee); }
            }
            export.SetCustomAttribute(new CustomAttributeBuilder(typeof(CExportAttribute).GetConstructor([typeof(string)])!, [Llvm.Name(alias)]));
        }
        for (nint ifunc = Llvm.LLVMGetFirstGlobalIFunc(module); ifunc != 0; ifunc = Llvm.LLVMGetNextGlobalIFunc(ifunc))
            if (Llvm.LLVMGetFirstUse(ifunc) != 0)
                throw new NotSupportedException($"GNU indirect function (ifunc) {Llvm.Name(ifunc)} is not supported; build without ifunc resolvers.");
        for (nint global = Llvm.LLVMGetFirstGlobal(module); global != 0; global = Llvm.LLVMGetNextGlobal(global))
        {
            if (Llvm.Name(global).StartsWith("llvm.", StringComparison.Ordinal) || IsUndefinedWeak(global))
                continue;
            bool threadLocal = Llvm.LLVMIsThreadLocal(global) != 0;
            if (threadLocal && Llvm.LLVMGetInitializer(global) == 0)
                throw new NotSupportedException($"External thread-local global requires a bitcode definition: {Llvm.Name(global)}");
            if (Llvm.LLVMGetInitializer(global) == 0 && Host is not null && !Cxx.HasGlobal(Llvm.Name(global)))
                Host.LibraryFor(Llvm.Name(global));
            else if (Llvm.LLVMGetInitializer(global) == 0 && !Cxx.HasGlobal(Llvm.Name(global)) && kernelStubs?.DataPackageOf(Llvm.Name(global)) is null)
                throw new NotSupportedException($"Unresolved external global: {Llvm.Name(global)}");
            Globals[global] = AddressField($"__global{Globals.Count}", threadLocal);
            if (threadLocal)
            {
                Globals[global].SetCustomAttribute(new CustomAttributeBuilder(typeof(ThreadStaticAttribute).GetConstructor(Type.EmptyTypes)!, []));
                ThreadGlobals[global] = MethodHolder().DefineMethod($"__tls{ThreadGlobals.Count}", MethodAttributes.Assembly | MethodAttributes.Static, typeof(nint), Type.EmptyTypes);
            }
        }
        foreach ((nint function, MethodInfo method) in Methods.ToArray())
        {
            try { new FunctionEmitter(this, function, (MethodBuilder)method).Emit(); }
            catch (Exception error) { throw CompilationError.InFunction(error, function); }
        }
        EmitInitializer(module);
        MethodBuilder? main = Methods.Where(pair => Llvm.Name(pair.Key) == "main").Select(pair => pair.Value).OfType<MethodBuilder>().SingleOrDefault()
            ?? Methods.Where(pair => Llvm.Name(pair.Key) == "_QQmain").Select(pair => pair.Value).OfType<MethodBuilder>().SingleOrDefault();
        if (main is null && !options.Library)
            throw new NotSupportedException("No main function found.");
        MethodBuilder? entry = options.Library ? null : EmitStartup(cilModule, EmitEntry(main!));
        foreach (TypeBuilder holder in fieldHolders.Concat(methodHolders).Concat((exportClasses ?? []).OfType<TypeBuilder>()).Distinct())
            holder.CreateType();
        calliHelper?.CreateType();
        MetadataBuilder metadata = assembly.GenerateMetadata(out BlobBuilder ilStream, out BlobBuilder fieldData);
        var indirectFixups = FinalizeIndirectSignatures(metadata);
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.LargeAddressAware | (options.Library ? Characteristics.Dll : 0)),
            new MetadataRootBuilder(metadata), ilStream, mappedFieldData: fieldData,
            entryPoint: options.Library ? default : MetadataTokens.MethodDefinitionHandle(entry!.MetadataToken));
        var image = new BlobBuilder();
        pe.Serialize(image);
        byte[] executable = image.ToArray();
        FinalizeIndirectCalls(executable, indirectFixups);
        // crossgen2 leaves AggressiveOptimization methods to the JIT, so a ReadyToRun image keeps them unmarked.
        if (options.ReadyToRun is null)
            CompileOnce(executable, [.. Methods.Values.OfType<MethodBuilder>().Select(method => method.Name)]);
        MakeDeterministic(executable);
        if (options.ReportSimd)
            SimdReport.Write(executable, scalarized, reductions, gathered, types.FragmentBits, Console.Error);
        if (options.DiagnoseLimits)
            LimitsReport.Write(executable, Methods.Where(pair => pair.Value is MethodBuilder).ToDictionary(pair => pair.Value.Name, pair =>
                Llvm.Blocks(pair.Key).Sum(block => Llvm.Instructions(block).Count())), Console.Error);
        File.WriteAllBytes(output, executable);
        File.WriteAllText(Path.ChangeExtension(output, ".runtimeconfig.json"), JsonSerializer.Serialize(new
        {
            // The framework band is pinned: patch and minor updates of .NET 10 roll forward, another major version does not
            // (DOTNET_ROLL_FORWARD=LatestMajor overrides this for a host that only has a later runtime).
            // Dynamic PGO is off: its instrumented tier-0 code costs translated C more than its profile-guided
            // devirtualization gains (6.6% over 24 benchmarks, PF-06); DOTNET_TieredPGO=1 turns it back on.
            // Call counting starts at a method's first call: the runtime's default waits until 100 ms pass without a
            // first call to any method, and translated programs keep making first calls, so their call-heavy code stayed
            // at tier 0 (JP-02); DOTNET_TC_CallCountingDelayMs=100 restores the default. System-mode programs that fork
            // keep the default: a child forked while the runtime's background thread compiles for tier 1 inherits the
            // locks that thread holds, and without the delay that thread is busy from the start (2 of 20 runs of
            // tests/system-fork.sh left a child hung, none with the default).
            runtimeOptions = new
            {
                tfm = "net10.0",
                rollForward = "Minor",
                framework = new { name = "Microsoft.NETCore.App", version = "10.0.0" },
                configProperties = options.Runtime == "system" && ForkingFunctions.Any(name => Llvm.LLVMGetNamedFunction(module, name) is nint fork && fork != 0 && Llvm.LLVMGetFirstUse(fork) != 0)
                    ? new Dictionary<string, object> { ["System.Runtime.TieredPGO"] = false }
                    : new Dictionary<string, object>
                    {
                        ["System.Runtime.TieredPGO"] = false,
                        ["System.Runtime.TieredCompilation.CallCountingDelayMs"] = 0,
                    },
            }
        }));
        string runtimePath = typeof(Memory).Assembly.Location;
        string runtimeOutput = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetFileName(runtimePath));
        if (Path.GetFullPath(runtimePath) != runtimeOutput)
            File.Copy(runtimePath, runtimeOutput, true);
        foreach (AssemblyName dependency in typeof(Memory).Assembly.GetReferencedAssemblies())
        {
            if (dependency.Name!.StartsWith("System", StringComparison.Ordinal) || dependency.Name.StartsWith("Microsoft", StringComparison.Ordinal))
                continue;
            string source = Assembly.Load(dependency).Location;
            string destination = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileName(source));
            if (Path.GetFullPath(source) != Path.GetFullPath(destination))
                File.Copy(source, destination, true);
        }
        foreach (string reference in options.CilReferences)
        {
            string destination = Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileName(reference));
            if (Path.GetFullPath(reference) != Path.GetFullPath(destination))
                File.Copy(reference, destination, true);
        }
        Host?.Build();
    }

    /// <summary>
    /// The registration class of a native extension's assembly (already loaded as a CIL reference): the one public, concrete
    /// NativeExtension subclass with a public parameterless constructor, in an assembly that declares the manifest's
    /// llvmnet.extension name and version.
    /// </summary>
    private static ConstructorInfo ExtensionProvider(ExtensionPackage extension)
    {
        Assembly library = Assembly.LoadFrom(extension.Assembly);
        string? declared = library.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == "llvmnet.extension")?.Value;
        if (declared != extension.Tag)
            throw new InvalidOperationException($"native extension '{extension.Name}': {extension.Assembly} declares llvmnet.extension {declared ?? "(none)"}, but its manifest describes {extension.Tag}.");
        ConstructorInfo[] providers = [.. library.GetExportedTypes()
            .Where(type => type.IsSubclassOf(typeof(NativeExtension)) && !type.IsAbstract)
            .Select(type => type.GetConstructor(Type.EmptyTypes)).OfType<ConstructorInfo>()];
        return providers.Length == 1 ? providers[0]
            : throw new InvalidOperationException($"native extension '{extension.Name}': {extension.Assembly} must define one public NativeExtension subclass with a public parameterless constructor, not {providers.Length}.");
    }

    /// <summary>
    /// How many methods Program holds besides internal ones, at most: its entry and initialization methods and, in a
    /// library, one public method (the function or its wrapper) per exported definition and one per public alias. Internal
    /// methods leave Program for further classes once these and they fill <see cref="MethodsPerType"/>, so that a library
    /// with tens of thousands of exports still loads (BE-49).
    /// <para>
    /// A library whose exports do not all fit Program (more than 65,527) places each export method in the class its name
    /// hashes to (<see cref="ExportClassIndex"/>): Program keeps those of class 0 and the others go to the public classes
    /// Program01 to ProgramFF, which this defines (BE-50). An export method is an exported function's, named by the
    /// function, or the wrapper of an exported alias of a static or hidden function, named by the alias; an alias of an
    /// exported function adds its name to the function's method, in that method's class.
    /// </para>
    /// </summary>
    private int ProgramMethods(nint module)
    {
        const int entries = 8;
        if (!options.Library) return entries;
        bool exported(nint global) => Llvm.IsExported(global) && (options.EmbeddedExports is null || options.EmbeddedExports.Contains(Llvm.Name(global)));
        List<string> methods = [.. Llvm.Functions(module).Where(function => Llvm.LLVMIsDeclaration(function) == 0 && exported(function)).Select(function => Llvm.Name(function))];
        int exports = methods.Count;
        for (nint alias = Llvm.LLVMGetFirstGlobalAlias(module); alias != 0; alias = Llvm.LLVMGetNextGlobalAlias(alias))
        {
            if (!exported(alias)) continue;
            exports++;
            nint aliasee = ResolveAlias(alias);
            if (Llvm.LLVMIsAFunction(aliasee) != 0 && Llvm.LLVMIsDeclaration(aliasee) == 0 && !exported(aliasee)) methods.Add(Llvm.Name(alias));
        }
        // Every export fits Program, which keeps them as BE-49 placed them.
        if (entries + exports <= MethodsInType) return entries + exports;
        int[] counts = new int[ExportClasses];
        foreach (string name in methods) counts[ExportClassIndex(name)]++;
        for (int index = 0; index < ExportClasses; index++)
        {
            // Program also holds its entry methods; a further class, its type initializer.
            int room = MethodsInType - (index == 0 ? entries : 1);
            if (counts[index] > room)
                throw new NotSupportedException($"This library exports {exports} functions and aliases, and the names of {counts[index]} of them hash to the class {ExportClassName(index)}, " +
                    $"but the CLR allows at most {MethodsInType} methods in one class, so that class holds at most {room} exports: rename or hide some of them (-fvisibility=hidden and visibility attributes select the exports).");
        }
        // A further class's type initializer reads a field of Program, so that Program's type initializer has run before
        // any of its exports does, as it has before an export of Program. The library's own code calls the functions
        // themselves and never enters these classes.
        FieldBuilder initialized = Program.DefineField("__llvmnet_exports", typeof(int), FieldAttributes.Assembly | FieldAttributes.Static);
        exportClasses = new TypeBuilder?[ExportClasses];
        for (int index = 1; index < ExportClasses; index++)
        {
            if (counts[index] == 0) continue;
            TypeBuilder exportClass = ((ModuleBuilder)Program.Module).DefineType(ExportClassName(index), TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            ILGenerator il = exportClass.DefineTypeInitializer().GetILGenerator();
            il.Emit(OpCodes.Ldsfld, initialized);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            exportClasses[index] = exportClass;
        }
        return entries + counts[0];
    }

    /// <summary>
    /// The class of a library's export method named <paramref name="name"/> when the library's exports do not fit
    /// Program: the first byte of the SHA-256 of the name's UTF-8 bytes, 0 for Program and 1 to 255 for Program01 to
    /// ProgramFF. It depends on the name alone, so an export keeps its class when other exports are added or removed,
    /// and the classes fill evenly (BE-50).
    /// </summary>
    internal static int ExportClassIndex(string name) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))[0];

    /// <summary>The name of export class <paramref name="index"/>: Program, or Program and the index in two hexadecimal digits.</summary>
    internal static string ExportClassName(int index) => index == 0 ? "Program" : $"Program{index:X2}";

    /// <summary>The class that holds the export method named <paramref name="name"/> (see <see cref="ProgramMethods"/>).</summary>
    private TypeBuilder ExportClass(string name)
    {
        if (exportClasses is null) return Program;
        int index = ExportClassIndex(name);
        return index == 0 ? Program : exportClasses[index] ?? throw new InvalidOperationException($"Export {name} was not counted for its class {ExportClassName(index)}.");
    }

    /// <summary>The class for the next <paramref name="methods"/> internal methods (see <see cref="MethodsPerType"/>).</summary>
    internal TypeBuilder MethodHolder(int methods = 1)
    {
        if (methodHolders.Count == 0)
        {
            methodHolders.Add(Program);
            methodsInHolder = programMethods;
        }
        if (methodsInHolder + methods > MethodsPerType)
        {
            methodHolders.Add(((ModuleBuilder)Program.Module).DefineType($"LlvmNet.Methods{methodHolders.Count}.Program", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed));
            methodsInHolder = 0;
        }
        methodsInHolder += methods;
        return methodHolders[^1];
    }

    private TypeBuilder FieldHolder()
    {
        if (fieldsInHolder == FieldsPerType)
        {
            fieldHolders.Add(((ModuleBuilder)Program.Module).DefineType($"__Statics{fieldHolders.Count}", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed));
            fieldsInHolder = 0;
        }
        fieldsInHolder++;
        return fieldHolders[^1];
    }

    /// <summary>
    /// The field of a global's or a constant's address. Program's type initializer writes it once, before any translated
    /// code runs, so on Program it is initonly: RyuJIT then reads it as a constant in code optimized once Program is
    /// initialized (impImportStaticReadOnlyField), as PF-17's reloads need (JP-04). A holder class past Program has no
    /// type initializer, and the runtime counts such a class as initialized from the start (IsInitedIfStaticDataAllocated),
    /// so code compiled before Program's initializer has written those fields would read them as zero: they stay
    /// writable, as do thread-local globals, whose getters write each thread's address. In a NativeAOT image Program has
    /// no type initializer either (EmitInitializer) and its fields stay writable too: ILC reads an initonly field as a
    /// constant only for a class whose type initializer it ran at build time, and these are written outside one.
    /// </summary>
    private FieldBuilder AddressField(string name, bool threadLocal)
    {
        TypeBuilder holder = FieldHolder();
        return holder.DefineField(name, typeof(nint), FieldAttributes.Assembly | FieldAttributes.Static |
            (holder == Program && !threadLocal && !options.NativeAot ? FieldAttributes.InitOnly : 0));
    }

    internal FieldBuilder Constant(nint value)
    {
        if (!constants.TryGetValue(value, out FieldBuilder? field))
        {
            field = AddressField($"__constant{constants.Count}", threadLocal: false);
            constants[value] = field;
            // Registered while the initializer fills the globals: a relocation that reads an aggregate constant from
            // memory, as a bitcast of a vector constant does under the scalar lowering. The constant is allocated and
            // filled there, before the relocation reads it; both leave the evaluation stack as they found it (BE-49).
            if (constantInitializer is ILGenerator il)
            {
                AllocateGlobal(il, Llvm.LLVMTypeOf(value), field, 0);
                InitializeGlobal(il, value, field);
            }
        }
        return field;
    }

    private MethodBuilder EmitEntry(MethodBuilder main)
    {
        nint llvmMain = Methods.First(pair => pair.Value == main).Key;
        Type[] parameters = Types.Parameters(Llvm.LLVMGlobalGetValueType(llvmMain));
        bool fortran = Llvm.Name(llvmMain) == "_QQmain" && main.ReturnType == typeof(void) && parameters.Length == 0;
        // Flang with -fdefault-integer-8 defines i64 main(i64, ...); the entry point converts argc and the exit status
        // at the boundary, as native start code does through registers.
        bool wide = main.ReturnType == typeof(long);
        bool wideCount = parameters.Length >= 1 && parameters[0] == typeof(long);
        // K&R-style main(argc) gets the count alone, as native start code leaves argv unread in its register.
        if (!fortran && (main.ReturnType != typeof(int) && !wide || !(parameters.Length == 0 ||
            parameters.Length is 1 or 2 or 3 && parameters[0] == (wideCount ? typeof(long) : typeof(int)) && parameters.Skip(1).All(parameter => parameter == typeof(nint)))))
            throw new NotSupportedException("The entry point must be int main(void), int main(int[, char **[, char **]]), or a Fortran main.");
        MethodBuilder entry = Program.DefineMethod("__Entry", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        ILGenerator il = entry.GetILGenerator();
        // Where Program's type initializer would have run: before the entry point's body.
        if (initializer is not null) il.Emit(OpCodes.Call, initializer);
        if (libcMain != 0)
        {
            // musl: __llvmnet_libc_main(argc, argv, envp, main) initializes libc, runs constructors, calls main and exit.
            MethodBuilder adapter = Program.DefineMethod("__llvmnet_main3", MethodAttributes.Private | MethodAttributes.Static, typeof(int), [typeof(int), typeof(nint), typeof(nint)]);
            ILGenerator call = adapter.GetILGenerator();
            LocalBuilder status = call.DeclareLocal(typeof(int));
            Label returned = call.BeginExceptionBlock();
            for (short index = 0; index < parameters.Length; index++)
            {
                call.Emit(OpCodes.Ldarg, index);
                if (index == 0 && wideCount) call.Emit(OpCodes.Conv_I8);
            }
            call.Emit(OpCodes.Call, main);
            if (fortran) call.Emit(OpCodes.Ldc_I4_0);
            if (wide) call.Emit(OpCodes.Conv_I4);
            call.Emit(OpCodes.Stloc, status);
            call.Emit(OpCodes.Leave, returned);
            EmitUncaughtTerminate(call, returned);
            call.EndExceptionBlock();
            call.Emit(OpCodes.Ldloc, status);
            call.Emit(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.InitializeStartup))!);
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.Arguments))!.GetMethod!);
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.EnvironmentVector))!.GetMethod!);
            il.Emit(OpCodes.Ldftn, adapter);
            il.Emit(OpCodes.Call, ResolveFunction(libcMain));
            il.Emit(OpCodes.Ret);
            return entry;
        }
        LocalBuilder result = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.Initialize))!);
        LocalBuilder count = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Stloc, count);
        Label done = il.BeginExceptionBlock();
        if (parameters.Length >= 1)
        {
            il.Emit(OpCodes.Ldloc, count);
            if (wideCount) il.Emit(OpCodes.Conv_I8);
        }
        if (parameters.Length >= 2)
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.Arguments))!.GetMethod!);
        if (parameters.Length == 3)
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.EnvironmentVector))!.GetMethod!);
        il.Emit(OpCodes.Call, main);
        if (fortran)
            il.Emit(OpCodes.Ldc_I4_0);
        if (wide)
            il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Leave, done);
        EmitUncaughtTerminate(il, done);
        il.BeginFinallyBlock();
        il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.Cleanup))!);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
        return entry;
    }

    /// <summary>
    /// The image's entry point. It asks the runtime whether this host can run the image before Program's type initializer
    /// runs, so an unsupported host (32-bit, Mono, an older runtime) prints one line and exits with status 1 instead of
    /// failing inside a type initializer (XP-06).
    /// </summary>
    private MethodBuilder EmitStartup(ModuleBuilder cilModule, MethodBuilder entry)
    {
        TypeBuilder startup = cilModule.DefineType("__Startup", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed);
        MethodBuilder main = startup.DefineMethod("Main", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        ILGenerator il = main.GetILGenerator();
        LocalBuilder problem = il.DeclareLocal(typeof(string));
        Label supported = il.DefineLabel();
        il.Emit(OpCodes.Ldstr, options.AbiTag);
        il.Emit(OpCodes.Ldstr, BuildInfo.Version);
        il.Emit(OpCodes.Call, typeof(AbiContract).GetMethod(nameof(AbiContract.Diagnose), [typeof(string), typeof(string)])!);
        il.Emit(OpCodes.Stloc, problem);
        il.Emit(OpCodes.Ldloc, problem);
        il.Emit(OpCodes.Brfalse, supported);
        il.Emit(OpCodes.Ldloc, problem);
        il.Emit(OpCodes.Call, typeof(AbiContract).GetMethod(nameof(AbiContract.Report))!);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(supported);
        // The entry point runs on a thread with the stack RLIMIT_STACK promises where the main thread has less (Windows).
        il.Emit(OpCodes.Ldftn, entry);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.RunEntry))!);
        il.Emit(OpCodes.Ret);
        startup.CreateType();
        return main;
    }

    /// <summary>
    /// The public CExport method <paramref name="name"/> of a library's function, or of a public alias of a static or
    /// hidden one, on <paramref name="owner"/> (Program, or the export class of a library whose exports do not fit it,
    /// BE-50), that calls the translated function. In a library that embeds
    /// the C library it first gives a .NET thread that has no musl thread state yet one (NativeCallbacks.Enter, a
    /// thread-local test on later calls). A vector of at most 16 bytes, which translated code returns as its bytes
    /// (TypeSystem.Return), a type of the library's own, it returns as its CIL vector type, as the runtime's exports
    /// return vectors, so that a program referencing the library (--cil-reference) resolves and calls it (BE-49).
    /// </summary>
    private MethodBuilder ExportWrapper(TypeBuilder owner, string name, nint function, MethodBuilder implementation)
    {
        nint signature = Llvm.LLVMGlobalGetValueType(function);
        nint returnType = Llvm.LLVMGetReturnType(signature);
        Type[] parameters = Types.Parameters(signature);
        MethodBuilder wrapper = owner.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, Types.Map(returnType), parameters);
        ILGenerator il = wrapper.GetILGenerator();
        if (options.EmbedLibc) il.Emit(OpCodes.Call, typeof(NativeCallbacks).GetMethod(nameof(NativeCallbacks.Enter))!);
        for (int index = 0; index < parameters.Length; index++)
            il.Emit(OpCodes.Ldarg, (short)index);
        il.Emit(OpCodes.Call, implementation);
        if (Types.ReturnsBytes(returnType)) new ValueEmitter(this, il).Vectors.FromBoundary(returnType);
        il.Emit(OpCodes.Ret);
        return wrapper;
    }

    /// <summary>A C++ exception no handler catches calls std::terminate with that exception current, as in native C++;
    /// otherwise the CLR would report it as an unhandled managed exception and never run the terminate handler.</summary>
    private static void EmitUncaughtTerminate(ILGenerator il, Label done)
    {
        il.BeginCatchBlock(typeof(CxxException));
        il.Emit(OpCodes.Callvirt, typeof(CxxException).GetProperty(nameof(CxxException.Handle))!.GetMethod!);
        il.Emit(OpCodes.Call, typeof(Cxx).GetMethod(nameof(Cxx.CallTerminate))!);
        il.Emit(OpCodes.Leave, done);
    }

    private void EmitInitializer(nint module)
    {
        foreach ((nint global, MethodBuilder accessor) in ThreadGlobals)
        {
            ILGenerator getter = accessor.GetILGenerator();
            FieldBuilder field = Globals[global];
            Label initialized = getter.DefineLabel();
            getter.Emit(OpCodes.Ldsfld, field);
            getter.Emit(OpCodes.Brtrue, initialized);
            nint type = Llvm.LLVMGlobalGetValueType(global);
            getter.Emit(OpCodes.Ldc_I8, Types.Size(type));
            getter.Emit(OpCodes.Ldc_I4, Math.Max(checked((int)Llvm.LLVMGetAlignment(global)), Types.Alignment(type)));
            getter.Emit(OpCodes.Call, typeof(ThreadStorage).GetMethod(nameof(ThreadStorage.Allocate))!);
            getter.Emit(OpCodes.Stsfld, field);
            InitializeGlobal(getter, Llvm.LLVMGetInitializer(global), field);
            getter.MarkLabel(initialized);
            getter.Emit(OpCodes.Ldsfld, field);
            getter.Emit(OpCodes.Ret);
        }
        // NativeAOT cannot run Program's type initializer at build time (it calls the runtime and allocates native memory),
        // so a type initializer would make every method of Program check on entry that it has run, and every method that
        // reads a global check before the read (`cmp [static base - 8], 0`, PF-26). An executable's entry point calls this
        // method first instead, before any translated code runs; NativeAOT builds no libraries, whose first call would.
        if (options.NativeAot && !options.Library)
            initializer = Program.DefineMethod("__llvmnet_initialize", MethodAttributes.Assembly | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        ILGenerator il = initializer?.GetILGenerator() ?? Program.DefineTypeInitializer().GetILGenerator();
        il.Emit(OpCodes.Ldstr, options.AbiTag);
        il.Emit(OpCodes.Ldstr, BuildInfo.Version);
        il.Emit(OpCodes.Call, typeof(AbiContract).GetMethod(nameof(AbiContract.Require), [typeof(string), typeof(string)])!);
        // Native extensions serve dlopen from the start (docs/dev/host-abi.md#dynamic-loading).
        foreach (ConstructorInfo provider in extensionProviders)
        {
            il.Emit(OpCodes.Newobj, provider);
            il.Emit(OpCodes.Call, typeof(NativeExtensions).GetMethod(nameof(NativeExtensions.Register))!);
        }
        // Native kernel packages: the resolver of the image's kernel stubs, and llvmnet_native_kernels (SV-13).
        foreach (KernelPackage package in options.KernelPackages)
        {
            il.Emit(OpCodes.Ldtoken, Program);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
            il.Emit(OpCodes.Callvirt, typeof(Type).GetProperty(nameof(Type.Assembly))!.GetMethod!);
            il.Emit(OpCodes.Ldstr, package.Name);
            il.Emit(OpCodes.Ldstr, package.Library);
            il.Emit(OpCodes.Ldstr, string.Join(" ", options.Runtime == "system" ? ["linux-x64"] : package.Runtimes.Keys));
            il.Emit(OpCodes.Call, typeof(NativeKernels).GetMethod(nameof(NativeKernels.Register))!);
        }
        // In system mode the loader has linked the extension's libraries; <llvmnet/ext.h> still answers for it.
        foreach (ExtensionPackage extension in options.SystemExtensions)
        {
            il.Emit(OpCodes.Ldstr, extension.Name);
            il.Emit(OpCodes.Ldstr, string.Join(" ", extension.Linux));
            il.Emit(OpCodes.Call, typeof(NativeExtensions).GetMethod(nameof(NativeExtensions.RegisterSystem))!);
        }
        // When linked, libc++abi's catch matcher (ports/libcxxabi/llvmnet-catch.cpp) decides which handlers catch an exception.
        // Callbacks from threads a host library started (NX-08) and the program's signal thread (LC-36) get musl thread
        // state from the musl port; images that use a native extension or embed the C library link these two, and so
        // does sigaction.
        nint attachThread = Llvm.LLVMGetNamedFunction(module, "__llvmnet_attach_thread");
        nint detachThread = Llvm.LLVMGetNamedFunction(module, "__llvmnet_detach_thread");
        if (attachThread != 0 && Llvm.LLVMIsDeclaration(attachThread) == 0 && detachThread != 0 && Llvm.LLVMIsDeclaration(detachThread) == 0)
        {
            il.Emit(OpCodes.Ldftn, Methods[attachThread]);
            il.Emit(OpCodes.Ldftn, Methods[detachThread]);
            il.Emit(OpCodes.Call, typeof(NativeCallbacks).GetMethod(nameof(NativeCallbacks.RegisterThreads))!);
        }
        nint catchMatcher = Llvm.LLVMGetNamedFunction(module, "__llvmnet_cxx_can_catch");
        if (catchMatcher != 0 && Llvm.LLVMIsDeclaration(catchMatcher) == 0)
        {
            il.Emit(OpCodes.Ldftn, Methods[catchMatcher]);
            il.Emit(OpCodes.Call, typeof(Cxx).GetMethod(nameof(Cxx.UseCatchMatcher))!);
        }
        foreach ((nint global, FieldBuilder field) in Globals)
        {
            if (ThreadGlobals.ContainsKey(global)) continue;
            // Shared with system mode's native objects (SV-15): the image's native library holds it.
            if (Host?.DataAccessor(global) is MethodInfo shared)
            {
                il.Emit(OpCodes.Call, shared);
                il.Emit(OpCodes.Stsfld, field);
                continue;
            }
            if (kernelStubs?.DataPackageOf(Llvm.Name(global)) is KernelPackage dataPackage)
            {
                // Shared with a kernel package (SV-13): the library's storage where the host has the library, which the
                // program's initializer fills below, so that its code and the program read one copy; otherwise the
                // program's own. Data only the library defines gets zeroed storage of its declared size there, as LLVM
                // may load from a declared global speculatively.
                Label own = il.DefineLabel(), store = il.DefineLabel();
                il.Emit(OpCodes.Ldstr, dataPackage.Name);
                il.Emit(OpCodes.Call, typeof(NativeKernels).GetMethod(nameof(NativeKernels.IsAvailable))!);
                il.Emit(OpCodes.Brfalse, own);
                il.Emit(OpCodes.Call, kernelStubs.Accessor(dataPackage, Llvm.Name(global)));
                il.Emit(OpCodes.Br, store);
                il.MarkLabel(own);
                nint type = Llvm.LLVMGlobalGetValueType(global);
                il.Emit(OpCodes.Ldc_I8, Math.Max(Types.Size(type), 1));
                il.Emit(OpCodes.Ldc_I4, Math.Max(checked((int)Llvm.LLVMGetAlignment(global)), Types.Alignment(type)));
                il.Emit(OpCodes.Call, typeof(Memory).GetMethod(nameof(Memory.AllocateGlobal))!);
                il.MarkLabel(store);
                il.Emit(OpCodes.Stsfld, field);
                continue;
            }
            if (Llvm.LLVMGetInitializer(global) == 0)
            {
                if (Host is not null && !Cxx.HasGlobal(Llvm.Name(global)))
                {
                    il.Emit(OpCodes.Ldstr, Host.LibraryFor(Llvm.Name(global)));
                    il.Emit(OpCodes.Ldstr, Llvm.Name(global));
                    il.Emit(OpCodes.Call, typeof(SystemAbi).GetMethod(nameof(SystemAbi.Symbol))!);
                }
                else
                {
                    il.Emit(OpCodes.Ldstr, Llvm.Name(global));
                    il.Emit(OpCodes.Call, typeof(Cxx).GetMethod(nameof(Cxx.Global))!);
                }
                il.Emit(OpCodes.Stsfld, field);
            }
            else
                AllocateGlobal(il, Llvm.LLVMGlobalGetValueType(global), field, checked((int)Llvm.LLVMGetAlignment(global)));
        }
        nint[] registered = [.. constants.Keys];
        foreach (nint value in registered)
            AllocateGlobal(il, Llvm.LLVMTypeOf(value), constants[value], 0);
        constantInitializer = il;
        foreach ((nint global, FieldBuilder field) in Globals)
            if (Llvm.LLVMGetInitializer(global) != 0 && !ThreadGlobals.ContainsKey(global))
            {
                try { InitializeGlobal(il, Llvm.LLVMGetInitializer(global), field); }
                catch (Exception error) { throw CompilationError.InGlobal(error, global); }
            }
        foreach (nint value in registered)
            InitializeGlobal(il, value, constants[value]);
        constantInitializer = null;
        // Before any translated code runs, so pointers taken anywhere resolve to their methods (PF-13).
        foreach ((nint function, (MethodInfo identity, MethodInfo target)) in AddressTaken)
        {
            bool variadic = Llvm.LLVMIsFunctionVarArg(Llvm.LLVMGlobalGetValueType(function)) != 0;
            il.Emit(OpCodes.Ldftn, identity);
            il.Emit(OpCodes.Ldftn, target);
            il.Emit(OpCodes.Call, typeof(SystemAbi).GetMethod(variadic ? nameof(SystemAbi.RegisterVariadicCallback) : nameof(SystemAbi.RegisterCallback))!);
            il.Emit(OpCodes.Pop);
        }
        if (libcInit != 0)
        {
            // An embedded C library starts as a program's would, without main: the host vectors, then __init_libc and the
            // constructors on this thread, the first to call the library (__llvmnet_libc_init in crt1.o).
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, typeof(string));
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.InitializeStartup))!);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.Arguments))!.GetMethod!);
            il.Emit(OpCodes.Call, typeof(ProcessRuntime).GetProperty(nameof(ProcessRuntime.EnvironmentVector))!.GetMethod!);
            il.Emit(OpCodes.Call, ResolveFunction(libcInit));
        }
        else if (libcMain == 0) il.Emit(OpCodes.Call, constructors);
        il.Emit(OpCodes.Ret);
        ILGenerator lifecycle = constructors.GetILGenerator();
        // A C++ exception that leaves a constructor calls std::terminate, as natively, where no handler is above the
        // constructors (BE-49).
        Label constructed = lifecycle.BeginExceptionBlock();
        foreach (nint function in LifecycleFunctions("llvm.global_dtors"))
        {
            MethodInfo destructor = ResolveFunction(function);
            lifecycle.Emit(OpCodes.Ldftn, Host is null ? destructor : Host.Callback(function, destructor));
            if ((libcMain != 0 || libcInit != 0) && libcFinalizer != 0)
            {
                // musl runs these through atexit, before it flushes stdio, as it does .fini_array entries.
                lifecycle.Emit(OpCodes.Call, ResolveFunction(libcFinalizer));
                lifecycle.Emit(OpCodes.Pop);
            }
            else
                lifecycle.Emit(OpCodes.Call, typeof(ProcessRuntime).GetMethod(nameof(ProcessRuntime.AtFini))!);
        }
        foreach (nint function in LifecycleFunctions("llvm.global_ctors"))
        {
            // A constructor's result is ignored, as the ELF loader ignores it (compiler-rt's __cpu_indicator_init returns int).
            MethodInfo constructor = ResolveFunction(function);
            lifecycle.Emit(OpCodes.Call, constructor);
            if (constructor.ReturnType != typeof(void)) lifecycle.Emit(OpCodes.Pop);
        }
        lifecycle.Emit(OpCodes.Leave, constructed);
        EmitUncaughtTerminate(lifecycle, constructed);
        lifecycle.EndExceptionBlock();
        lifecycle.Emit(OpCodes.Ret);

        IEnumerable<nint> LifecycleFunctions(string name)
        {
            nint global = Llvm.LLVMGetNamedGlobal(module, name);
            if (global == 0)
                return [];
            nint initializer = Llvm.LLVMGetInitializer(global);
            List<(ulong Priority, nint Function)> functions = [];
            for (uint index = 0; index < Types.ElementCount(Llvm.LLVMTypeOf(initializer)); index++)
            {
                nint entry = Llvm.LLVMGetAggregateElement(initializer, index);
                nint function = ResolveAlias(Llvm.LLVMGetAggregateElement(entry, 1));
                // A null entry runs nothing, nor does an undefined one, whose call would be undefined behavior.
                if (Llvm.LLVMIsNull(function) != 0 || Llvm.LLVMIsUndef(function) != 0 || Llvm.LLVMIsPoison(function) != 0)
                    continue;
                if (Llvm.LLVMIsAFunction(function) == 0 || Llvm.LLVMCountParams(function) != 0 ||
                    name == "llvm.global_dtors" && Types.Map(Llvm.LLVMGetReturnType(Llvm.LLVMGlobalGetValueType(function))) != typeof(void))
                    throw new NotSupportedException($"Unsupported global constructor/destructor: {Llvm.Print(Llvm.LLVMGetAggregateElement(entry, 1))}");
                // An unsigned i32 priority, of which native code counts at most 65535, the default's (AsmPrinter's
                // getLimitedValue): higher ones run among the default's entries, in their order (BE-49).
                functions.Add((Math.Min(unchecked((uint)Llvm.LLVMConstIntGetSExtValue(Llvm.LLVMGetAggregateElement(entry, 0))), 65535UL), function));
            }
            return functions.OrderBy(item => item.Priority).Select(item => item.Function);
        }
    }

    private void AllocateGlobal(ILGenerator il, nint type, FieldBuilder field, int alignment)
    {
        il.Emit(OpCodes.Ldc_I8, Types.Size(type));
        il.Emit(OpCodes.Ldc_I4, Math.Max(alignment, Types.Alignment(type)));
        il.Emit(OpCodes.Call, typeof(Memory).GetMethod(nameof(Memory.AllocateGlobal))!);
        il.Emit(OpCodes.Stsfld, field);
    }

    private void InitializeGlobal(ILGenerator il, nint value, FieldBuilder field)
    {
        var emitter = new ValueEmitter(this, il);
        var data = new ConstantData(Types, value);
        foreach ((long index, byte[] bytes) in data.Chunks)
        {
            long offset = index * ConstantData.ChunkSize;
            FieldBuilder blob = FieldHolder().DefineInitializedData($"__data{field.Name}_{offset}", bytes, FieldAttributes.Assembly | FieldAttributes.Static);
            il.Emit(OpCodes.Ldsfld, field);
            emitter.Offset(offset);
            il.Emit(OpCodes.Ldsflda, blob);
            il.Emit(OpCodes.Conv_I);
            il.Emit(OpCodes.Ldc_I8, (long)bytes.Length);
            il.Emit(OpCodes.Call, typeof(Memory).GetMethod(nameof(Memory.Copy))!);
            il.Emit(OpCodes.Pop);
        }
        foreach ((long offset, nint relocation) in data.Relocations)
        {
            il.Emit(OpCodes.Ldsfld, field);
            emitter.Offset(offset);
            emitter.Load(relocation);
            emitter.StoreMemory(Llvm.LLVMTypeOf(relocation));
        }
    }
}
