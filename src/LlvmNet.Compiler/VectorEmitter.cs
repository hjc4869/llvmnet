using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using LlvmNet.Runtime;

namespace LlvmNet;

/// <summary>
/// The typed lowering of LLVM vector code (ADR-16 Level 1, docs/plan/12-simd.md): vector values are fragments of
/// <see cref="Vector128{T}"/> or <see cref="Vector256{T}"/> (<see cref="VectorShape"/>), and each instruction becomes the
/// Vector128 or Vector256 operations of its fragments, which RyuJIT and ILC compile to the host's SIMD instructions.
/// Lane-changing operations (casts, masks of another lane width) go through Widen and Narrow, shuffles through constant
/// Shuffle and select operations, and the rare operations with no vector instruction (integer division, variable shifts,
/// partial memory accesses) through <see cref="Vectors"/>. Where values of the two fragment widths meet (casts, masks,
/// shuffles), <see cref="Part"/> views one in the other's width. A function whose vector code has no lowering here is
/// scalarized by LLVM first (<see cref="Legalize"/>), as all vector code was before.
/// </summary>
internal sealed class VectorEmitter(ValueEmitter values, ILGenerator il, TypeSystem types)
{
    private static readonly ConcurrentDictionary<(Type Owner, string Name, Type? Lane, string Parameters), MethodInfo> Methods = [];
    private readonly Dictionary<Type, Stack<LocalBuilder>> temporaries = [];

    /// <summary>
    /// Scalarizes, through LLVM's scalarizer, every function with vector code this lowering does not translate (lanes of
    /// no CIL vector type such as i24 or i128, atomics, vector intrinsics without a lowering; the driver has expanded
    /// vector getelementptrs into address arithmetic, llvmnet_expand_vector_geps), so
    /// that only typed vectors remain at its boundaries; and every function whose vector code moves more lanes than it
    /// computes on. Each lane inserted or extracted costs an instruction in Vector128 form and nothing as scalars, and
    /// each operation on N lanes saves N - 1 scalar operations, so a function stays vector code when its operations save
    /// at least as much as its lane traffic costs. Vectorized loops save far more; what fails the test is the x86-64
    /// ABI's two-float &lt;2 x float&gt; and SROA's small arrays, used as containers with an occasional two-lane
    /// operation InstCombine formed (Bullet ran 4% slower with those typed). Without <paramref name="cost"/> (the hidden
    /// --vector-lowering=typed) only what the lowering does not translate is scalarized. Returns each scalarized
    /// function's name with the reason, null for one scalarized by this cost; <paramref name="computes"/> tells whether a
    /// function that stays vector code computes on lanes, which makes NativeAOT target x86-64-v2 (Driver). With
    /// <paramref name="gathers"/> the strided gathers of a function that stays vector code become wide loads and a
    /// shuffle (SV-40, llvmnet_strided_gathers), whose inserts the cost does not count; <paramref name="gathered"/> names
    /// the functions that had any, with the counts of gathers and of the wide loads they take.
    /// </summary>
    internal static unsafe List<(string Function, string? Reason)> Legalize(TypeSystem types, nint module, bool cost, bool gathers, out bool computes,
        out List<(string Function, uint Gathers, uint Loads)> gathered)
    {
        List<nint> functions = [];
        List<(string, string?)> report = [];
        computes = false;
        gathered = [];
        foreach (nint function in Llvm.Functions(module))
        {
            if (Llvm.LLVMIsDeclaration(function) != 0) continue;
            string? reason = null;
            long saved = 0, traffic = 0;
            foreach (nint instruction in Llvm.Blocks(function).SelectMany(Llvm.Instructions))
            {
                reason ??= Unsupported(types, instruction);
                if (reason is not null) break;
                int opcode = Llvm.LLVMGetInstructionOpcode(instruction);
                if (opcode is 50 or 51 && types.Vector(Llvm.LLVMTypeOf(Llvm.LLVMGetOperand(instruction, 0))) is not null) traffic++;
                else saved += Saved(types, instruction, opcode);
            }
            uint lanes = 0;
            if (reason is null && gathers && traffic != 0) Llvm.StridedGathers(function, (uint)types.FragmentBits, 0, out lanes, out _);
            if (reason is null && (!cost || traffic - lanes <= saved))
            {
                if (lanes != 0) gathered.Add((Llvm.Name(function), Llvm.StridedGathers(function, (uint)types.FragmentBits, 1, out _, out uint loads), loads));
                computes |= saved > 0;
                continue;
            }
            functions.Add(function);
            report.Add((Llvm.Name(function), reason));
        }
        if (functions.Count == 0) return report;
        nint[] handles = [.. functions];
        fixed (nint* pointer = handles)
            Llvm.ScalarizeFunctions(pointer, (uint)handles.Length);
        return report;
    }

    /// <summary>
    /// Recognizes in the functions that stay vector code the two widening reductions LLVM's x86 backend matches (SV-21): a
    /// sum of absolute differences of bytes becomes psadbw and a sum of products of 16-bit integers pmaddwd, through the
    /// target intrinsic helpers, which run the instruction where the host has it (Sse2.SumAbsoluteDifferences and
    /// MultiplyAddAdjacent, AVX2's, AdvSimd's pairwise additions) and an exact composition elsewhere. Their literal
    /// dataflow, widening each lane to 32 bits first, ran 1.4 to 1.6 times native with the neutral API (SIMD survey).
    /// With --vector-width=256 chunks of 32 bytes take AVX2's forms. The rounding average of bytes or halfwords computed
    /// in wider lanes, lshr(a + b + 1, 1), becomes pavgb or pavgw the same way (SV-28). Returns the functions that got
    /// any, with the counts.
    /// </summary>
    internal static List<(string Function, uint Differences, uint Products, uint Averages)> Idioms(TypeSystem types, nint module)
    {
        List<(string, uint, uint, uint)> report = [];
        foreach (nint function in Llvm.Functions(module))
        {
            if (Llvm.LLVMIsDeclaration(function) != 0) continue;
            uint differences = Llvm.WideningReductions(function, (uint)types.FragmentBits, out uint products);
            uint averages = Llvm.RoundingAverages(function, (uint)types.FragmentBits);
            if (differences + products + averages != 0) report.Add((Llvm.Name(function), differences, products, averages));
        }
        return report;
    }

    /// <summary>What <see cref="Idioms"/> did to one function, as -v and --report-simd print it.</summary>
    internal static string Describe(uint differences, uint products, uint averages = 0) => string.Join(", ",
        new[] { (Count: differences, What: "sum", Of: "absolute differences as psadbw"), (Count: products, What: "sum", Of: "products as pmaddwd"),
            (Count: averages, What: "rounding average", Of: "bytes or halfwords as pavgb or pavgw") }
            .Where(part => part.Count != 0).Select(part => $"{part.Count} {part.What}{(part.Count == 1 ? "" : "s")} of {part.Of}"));

    /// <summary>What <see cref="Legalize"/> made of one function's strided gathers, as -v and --report-simd print it.</summary>
    internal static string DescribeGathers(uint gathers, uint loads) =>
        $"{gathers} strided gather{(gathers == 1 ? "" : "s")} from {loads} wide load{(loads == 1 ? "" : "s")}";

    /// <summary>The scalar operations a vector instruction saves: one fewer than the lanes it computes on (arithmetic,
    /// comparisons, conversions, vector selects, vector intrinsics); zero for moves, shuffles and everything else.</summary>
    private static long Saved(TypeSystem types, nint instruction, int opcode)
    {
        long Lanes(nint value) => types.Vector(Llvm.LLVMTypeOf(value)) is VectorShape shape ? shape.Lanes - 1 : 0;
        return opcode switch
        {
            >= 8 and <= 25 or 66 => Lanes(instruction),
            42 or 43 or >= 30 and <= 40 or 60 or 69 => Lanes(Llvm.LLVMGetOperand(instruction, 0)),
            46 => Lanes(Llvm.LLVMGetOperand(instruction, 0)),
            45 when Llvm.LLVMGetCalledValue(instruction) is nint target && Llvm.LLVMIsAFunction(target) != 0 &&
                Llvm.Name(target).StartsWith("llvm.", StringComparison.Ordinal) &&
                Llvm.Name(target).Split('.') is not [_, "vector", "reverse" or "insert" or "extract", ..] =>
                Math.Max(Lanes(instruction), Llvm.LLVMGetNumArgOperands(instruction) == 0 ? 0 : Lanes(Llvm.LLVMGetOperand(instruction, 0))),
            _ => 0
        };
    }

    /// <summary>Why the lowering does not translate the instruction, or null when it does or the instruction has no vectors.</summary>
    internal static string? Unsupported(TypeSystem types, nint instruction)
    {
        int opcode = Llvm.LLVMGetInstructionOpcode(instruction);
        bool vectors = false;
        nint result = Llvm.LLVMTypeOf(instruction);
        foreach (nint type in Enumerable.Range(0, Llvm.LLVMGetNumOperands(instruction)).Select(index => Llvm.LLVMTypeOf(Llvm.LLVMGetOperand(instruction, (uint)index))).Append(result))
        {
            if (TypeSystem.Kind(type) != 13) continue;
            // Masks are read, written and converted to integers as bits in one ulong, so a wider one has no shape.
            if (types.Vector(type) is null)
                return TypeSystem.Kind(Llvm.LLVMGetElementType(type)) == 8 && TypeSystem.Width(Llvm.LLVMGetElementType(type)) == 1
                    ? $"more than 64 i1 lanes in {Llvm.PrintType(type)}" : $"lanes of {Llvm.PrintType(type)}";
            vectors = true;
        }
        if (!vectors) return null;
        switch (opcode)
        {
            case 29: return "vector getelementptr";
            case 27 or 28 when Llvm.LLVMGetOrdering(instruction) != 0: return "atomic vector access";
            case 56 or 57: return "atomic vector access";
            case 49: return "va_arg of a vector";
            case 14 or 15 or 17 or 18 or 19 or 20 or 21 or 22 when types.Vector(result) is { Mask: true }: return "i1 vector division or shift";
            case 33 or 34 when types.Vector(result) is { Mask: true }: return "conversion of floating-point lanes to i1";
            case 35 or 36 when types.Vector(Llvm.LLVMTypeOf(Llvm.LLVMGetOperand(instruction, 0))) is { Mask: true }: return "conversion of i1 lanes to floating point";
            case 45:
                nint target = Llvm.LLVMGetCalledValue(instruction);
                string name = Llvm.LLVMIsAFunction(target) != 0 ? Llvm.Name(target) : "";
                if (name.StartsWith("llvm.", StringComparison.Ordinal) && !Intrinsics(name, result) && TargetIntrinsics.Helper(name) is null)
                    return name;
                return null;
        }
        return null;
    }

    /// <summary>The vector intrinsics <see cref="Intrinsic"/> translates; the floating-point reductions are lowered lane by
    /// lane by the function emitter.</summary>
    private static bool Intrinsics(string name, nint result)
    {
        string operation = name.Split('.')[1];
        if (name.StartsWith("llvm.vector.reduce.", StringComparison.Ordinal))
            return name.Split('.')[3] is "add" or "mul" or "and" or "or" or "xor" or "smax" or "smin" or "umax" or "umin" or
                "fadd" or "fmul" or "fmax" or "fmin" or "fmaximum" or "fminimum";
        bool floating = TypeSystem.Kind(result) == 13 && TypeSystem.Kind(Llvm.LLVMGetElementType(result)) is 2 or 3;
        int bits = TypeSystem.Kind(result) == 13 ? TypeSystem.Width(Llvm.LLVMGetElementType(result)) : 0;
        return operation switch
        {
            "smin" or "smax" or "umin" or "umax" or "abs" => true,
            "ctpop" or "ctlz" or "cttz" or "bitreverse" or "fshl" or "fshr" => bits >= 8,
            "bswap" => bits >= 16,
            "fptosi" or "fptoui" => bits >= 8 && name.Contains(".sat.", StringComparison.Ordinal),
            "vector" => name.Split('.')[2] is "reverse" or "insert" or "extract",
            "fabs" or "sqrt" or "fma" or "fmuladd" or "minnum" or "maxnum" or "minimum" or "maximum" or "copysign" or
                "floor" or "ceil" or "trunc" or "roundeven" or "rint" or "nearbyint" or "round" => floating,
            "sadd" or "uadd" or "ssub" or "usub" => name.Contains(".sat.", StringComparison.Ordinal),
            _ => false
        };
    }

    // ---- Vector128 API ----

    /// <summary>Vector128 or Vector256, whose static methods operate on fragments of <paramref name="bits"/>.</summary>
    private static Type Owner(int bits) => bits == 256 ? typeof(Vector256) : typeof(Vector128);

    /// <summary>The Vector128 (or, for 256 <paramref name="bits"/>, Vector256) method with these parameter types: a
    /// non-generic overload, or the generic method instantiated with <paramref name="lane"/>.</summary>
    private static MethodInfo Api(int bits, string name, Type? lane, params Type[] parameters) => Lookup(Owner(bits), name, lane, parameters);

    /// <summary>A helper of <see cref="Vectors"/> with these parameter types, generic ones instantiated with the lane.</summary>
    private static MethodInfo Helper(string name, Type? lane, params Type[] parameters) => Lookup(typeof(Vectors), name, lane, parameters);

    /// <summary>
    /// The operators of Vector128&lt;T&gt; and Vector256&lt;T&gt; for the element-wise methods of the same meaning. RyuJIT
    /// expands the operators itself, while .NET 10 implements Add, Xor, ShiftLeft and the others with them and relies on
    /// inlining, which RyuJIT stops in a method of about 920 locals (90% of JitMaxLocalsToTrack); a large translated
    /// function would call them.
    /// </summary>
    private static readonly Dictionary<string, string> Operators = new()
    {
        ["Add"] = "op_Addition",
        ["Subtract"] = "op_Subtraction",
        ["Multiply"] = "op_Multiply",
        ["Divide"] = "op_Division",
        ["BitwiseAnd"] = "op_BitwiseAnd",
        ["BitwiseOr"] = "op_BitwiseOr",
        ["Xor"] = "op_ExclusiveOr",
        ["OnesComplement"] = "op_OnesComplement",
        ["Negate"] = "op_UnaryNegation",
        ["ShiftLeft"] = "op_LeftShift",
        ["ShiftRightArithmetic"] = "op_RightShift",
        ["ShiftRightLogical"] = "op_UnsignedRightShift",
    };

    private static MethodInfo Lookup(Type type, string name, Type? lane, Type[] parameters) =>
        Methods.GetOrAdd((type, name, lane, string.Join(",", parameters.Select(parameter => parameter.FullName))), _ =>
        {
            (Type declaring, string member) = (type, name);
            if ((type == typeof(Vector128) || type == typeof(Vector256)) && Operators.TryGetValue(name, out string? op) &&
                parameters[0].IsGenericType && parameters[0].GetGenericTypeDefinition() == (type == typeof(Vector128) ? typeof(Vector128<>) : typeof(Vector256<>)))
                (declaring, member) = (parameters[0], op);
            MethodInfo[] candidates = declaring.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(method => method.Name == member)
                .OrderBy(method => method.IsGenericMethodDefinition).ToArray();
            foreach (MethodInfo method in candidates)
            {
                MethodInfo candidate = method;
                if (method.IsGenericMethodDefinition)
                {
                    if (lane is null || method.GetGenericArguments().Length != 1) continue;
                    try { candidate = method.MakeGenericMethod(lane); }
                    catch (ArgumentException) { continue; }
                }
                if (candidate.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameters))
                    return candidate;
            }
            throw new MissingMethodException($"{type.Name}.{name}({string.Join(", ", parameters.Select(parameter => parameter.Name))})");
        });

    /// <summary>A fragment of <paramref name="bits"/> of <paramref name="lane"/>: Vector128 or Vector256.</summary>
    private static Type V(Type lane, int bits) => (bits == 256 ? typeof(Vector256<>) : typeof(Vector128<>)).MakeGenericType(lane);
    /// <summary>Half a fragment: Vector64 or Vector128.</summary>
    private static Type Half(Type lane, int bits) => (bits == 256 ? typeof(Vector128<>) : typeof(Vector64<>)).MakeGenericType(lane);

    /// <summary>A generic Vector128 (or Vector256) operation on fragments of <paramref name="lane"/>, such as Add or ConditionalSelect.</summary>
    private void Call(string name, Type lane, int arity, int bits) => il.Emit(OpCodes.Call, Api(bits, name, lane, Enumerable.Repeat(V(lane, bits), arity).ToArray()));

    private void As(Type from, Type to, int bits)
    {
        if (from == to) return;
        Type owner = Owner(bits);
        il.Emit(OpCodes.Call, Methods.GetOrAdd((owner, "As", from, to.FullName!), _ =>
            owner.GetMethods().Single(method => method.Name == "As" && method.GetGenericArguments().Length == 2).MakeGenericMethod(from, to)));
    }

    private void Zero(Type lane, int bits) => il.Emit(OpCodes.Call, V(lane, bits).GetProperty("Zero")!.GetMethod!);
    private void AllBitsSet(Type lane, int bits) => il.Emit(OpCodes.Call, V(lane, bits).GetProperty("AllBitsSet")!.GetMethod!);

    private static Type Unsigned(Type lane) =>
        lane == typeof(sbyte) ? typeof(byte) : lane == typeof(short) ? typeof(ushort) : lane == typeof(int) ? typeof(uint) : lane == typeof(long) ? typeof(ulong) : lane;

    private static Type Signed(int bits) => bits switch { 8 => typeof(sbyte), 16 => typeof(short), 32 => typeof(int), _ => typeof(long) };

    /// <summary>The integer lane of a mask that compares lanes of this type.</summary>
    private static Type IntegerLane(Type lane) => lane == typeof(float) ? typeof(int) : lane == typeof(double) ? typeof(long) : lane;

    private LocalBuilder Rent(Type type)
    {
        if (temporaries.TryGetValue(type, out Stack<LocalBuilder>? pool) && pool.TryPop(out LocalBuilder? local)) return local;
        return il.DeclareLocal(type);
    }

    private void Release(LocalBuilder local)
    {
        if (!temporaries.TryGetValue(local.LocalType, out Stack<LocalBuilder>? pool)) temporaries.Add(local.LocalType, pool = new());
        pool.Push(local);
    }

    /// <summary>Pushes a value of the shape built fragment by fragment: the fragment itself, or the fragments stored
    /// into a temporary struct that is then loaded.</summary>
    private void Build(VectorShape shape, Action<int> fragment)
    {
        if (shape.Fragments == 1)
        {
            fragment(0);
            return;
        }
        LocalBuilder temporary = Rent(shape.Cil);
        for (int index = 0; index < shape.Fragments; index++)
        {
            il.Emit(OpCodes.Ldloca, temporary);
            fragment(index);
            il.Emit(OpCodes.Stfld, shape.Fields[index]);
        }
        il.Emit(OpCodes.Ldloc, temporary);
        Release(temporary);
    }

    private VectorShape Shape(nint value) => types.Vector(Llvm.LLVMTypeOf(value)) ?? throw new NotSupportedException($"Unsupported vector type: {Llvm.PrintType(Llvm.LLVMTypeOf(value))}");

    private static bool IsConstant(nint value) => Llvm.LLVMIsConstant(value) != 0 && Llvm.LLVMIsAConstantExpr(value) == 0 &&
        Llvm.LLVMIsAGlobalVariable(value) == 0 && Llvm.LLVMIsAFunction(value) == 0 && Llvm.LLVMIsAGlobalAlias(value) == 0;

    /// <summary>Pushes fragment <paramref name="index"/> of a vector value in its own shape.</summary>
    private void Fragment(nint value, int index)
    {
        VectorShape shape = Shape(value);
        if (IsConstant(value))
        {
            ConstantFragment(value, shape, index);
            return;
        }
        values.Load(value);
        if (shape.Fragments > 1) il.Emit(OpCodes.Ldfld, shape.Fields[index]);
    }

    /// <summary>
    /// Pushes fragment <paramref name="index"/> of a value of <paramref name="shape"/>, whose own fragments
    /// <paramref name="source"/> pushes, viewed as fragments of <paramref name="bits"/> (SV-41): a Vector128 of it is a
    /// half of one of its Vector256 fragments (GetLower, GetUpper), a Vector256 two of its Vector128 fragments, or one
    /// with undefined upper lanes (ToVector256Unsafe, no instruction). Fragments past the value's are zero.
    /// </summary>
    private void Part(VectorShape shape, Action<int> source, int bits, int index)
    {
        int first = bits < shape.Bits ? index / 2 : bits > shape.Bits ? 2 * index : index;
        if (first >= shape.Fragments)
        {
            Zero(shape.Lane, bits);
            return;
        }
        source(first);
        if (bits < shape.Bits)
            il.Emit(OpCodes.Call, Api(256, index % 2 == 0 ? "GetLower" : "GetUpper", shape.Lane, V(shape.Lane, 256)));
        else if (bits > shape.Bits && first + 1 < shape.Fragments)
        {
            source(first + 1);
            il.Emit(OpCodes.Call, Api(256, "Create", shape.Lane, V(shape.Lane, 128), V(shape.Lane, 128)));
        }
        else if (bits > shape.Bits)
            il.Emit(OpCodes.Call, Api(128, "ToVector256Unsafe", shape.Lane, V(shape.Lane, 128)));
    }

    // ---- Constants ----

    internal void Constant(nint value, VectorShape shape) => Build(shape, index => ConstantFragment(value, shape, index));

    /// <summary>Fragment <paramref name="index"/> of a constant vector, as Vector128.Create of its lanes, which RyuJIT folds
    /// into a constant; lanes that are constant expressions (addresses) are computed. Padding and undefined lanes are zero.</summary>
    private void ConstantFragment(nint value, VectorShape shape, int index)
    {
        int first = index * shape.PerFragment;
        if (Llvm.LLVMIsNull(value) != 0 || Llvm.LLVMIsUndef(value) != 0 || Llvm.LLVMIsPoison(value) != 0)
        {
            Zero(shape.Lane, shape.Bits);
            return;
        }
        nint[] lanes = Enumerable.Range(first, Math.Min(shape.PerFragment, shape.Lanes - first))
            .Select(lane => Llvm.LLVMGetAggregateElement(value, (uint)lane)).ToArray();
        bool Undefined(nint lane) => lane == 0 || Llvm.LLVMIsUndef(lane) != 0 || Llvm.LLVMIsPoison(lane) != 0;
        bool Literal(nint lane) => Undefined(lane) || Llvm.LLVMIsAConstantInt(lane) != 0 || Llvm.LLVMIsAConstantFP(lane) != 0 || Llvm.LLVMIsNull(lane) != 0;
        long Bits(nint lane)
        {
            if (Undefined(lane)) return 0;
            if (Llvm.LLVMIsAConstantFP(lane) != 0)
            {
                byte[] bits = Llvm.Bits(lane);
                return shape.Lane == typeof(float) ? BitConverter.ToInt32(bits) : BitConverter.ToInt64(bits);
            }
            if (Llvm.LLVMIsAConstantInt(lane) == 0) return 0;
            long number = Llvm.LLVMConstIntGetSExtValue(lane);
            return shape.Mask ? -(number & 1) : number;
        }
        if (lanes.All(Literal))
        {
            long[] bits = lanes.Select(Bits).ToArray();
            if (bits.All(lane => lane == 0))
            {
                Zero(shape.Lane, shape.Bits);
                return;
            }
            if (bits.All(lane => lane == bits[0]))
            {
                Scalar(shape.Lane, bits[0]);
                il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, shape.Lane));
                return;
            }
            for (int lane = 0; lane < shape.PerFragment; lane++)
                Scalar(shape.Lane, lane < bits.Length ? bits[lane] : 0);
        }
        else
        {
            for (int lane = 0; lane < shape.PerFragment; lane++)
            {
                if (lane >= lanes.Length || Literal(lanes[lane]))
                {
                    Scalar(shape.Lane, lane < lanes.Length ? Bits(lanes[lane]) : 0);
                    continue;
                }
                LoadLane(lanes[lane]);
                if (shape.Lane == typeof(long)) il.Emit(OpCodes.Conv_I8);
            }
        }
        il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, Enumerable.Repeat(shape.Lane, shape.PerFragment).ToArray()));
    }

    /// <summary>
    /// Pushes a scalar that becomes a vector lane. To ILC a function's address (ldftn) is a relocatable constant, and RyuJIT
    /// folds a Vector128.Create or WithElement of constants into a vector literal holding the handles' values at compile
    /// time, without their relocations, so a vector of function addresses compared unequal to every function pointer as
    /// NativeAOT (SPEC CPU2017 502.gcc_r's gimplify_expr compares one with eight; the JIT folds the real addresses). Such
    /// lanes, and constant expressions that may contain one, go through Vectors.Opaque, which ILC does not fold.
    /// </summary>
    private void LoadLane(nint lane)
    {
        values.Load(lane);
        nint stripped = Llvm.LLVMIsAGlobalAlias(lane) != 0 ? Llvm.LLVMAliasGetAliasee(lane) : lane;
        if (Llvm.LLVMIsAFunction(stripped) == 0 && Llvm.LLVMIsAConstantExpr(stripped) == 0) return;
        Type type = TypeSystem.Kind(Llvm.LLVMTypeOf(lane)) == 12 ? typeof(nint) : types.Map(Llvm.LLVMTypeOf(lane));
        if (type == typeof(nint) || type == typeof(int) || type == typeof(long))
            il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(type == typeof(nint) ? nameof(Vectors.OpaqueAddress) : nameof(Vectors.Opaque), [type])!);
    }

    /// <summary>Pushes a lane constant from its bits. Float NaNs go through their bits, because RyuJIT holds float constants
    /// as doubles and would quiet a signaling NaN.</summary>
    private void Scalar(Type lane, long bits)
    {
        if (lane == typeof(float))
        {
            float number = BitConverter.Int32BitsToSingle((int)bits);
            if (float.IsNaN(number))
            {
                il.Emit(OpCodes.Ldc_I4, (int)bits);
                il.Emit(OpCodes.Call, typeof(MathIntrinsics).GetMethod(nameof(MathIntrinsics.SingleFromBits))!);
            }
            else
                il.Emit(OpCodes.Ldc_R4, number);
        }
        else if (lane == typeof(double))
            il.Emit(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(bits));
        else if (lane == typeof(long))
            il.Emit(OpCodes.Ldc_I8, bits);
        else
            il.Emit(OpCodes.Ldc_I4, unchecked((int)bits));
    }

    // ---- Memory ----

    /// <summary>Reads a vector from the address on the stack, touching exactly its store size (8 bytes for a 64-bit
    /// vector, 12 for three 32-bit lanes); an i1 vector is read as LLVM stores it, one bit per lane.</summary>
    internal void Read(nint type, VectorShape shape, bool isVolatile)
    {
        long size = types.StoreSize(type);
        LocalBuilder address = Rent(typeof(nint));
        il.Emit(OpCodes.Stloc, address);
        if (shape.Mask)
        {
            LocalBuilder bits = Rent(typeof(ulong));
            il.Emit(OpCodes.Ldloc, address);
            il.Emit(OpCodes.Ldc_I4, checked((int)size));
            il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(nameof(Vectors.LoadBits))!);
            if (isVolatile) il.Emit(OpCodes.Call, typeof(Thread).GetMethod(nameof(Thread.MemoryBarrier))!);
            il.Emit(OpCodes.Stloc, bits);
            Build(shape, index =>
            {
                il.Emit(OpCodes.Ldloc, bits);
                MaskFromBits(shape, index);
            });
            Release(bits);
        }
        else
        {
            int fragmentBytes = shape.Bits / 8;
            Build(shape, index =>
            {
                il.Emit(OpCodes.Ldloc, address);
                values.Offset((long)fragmentBytes * index);
                int bytes = (int)Math.Min(fragmentBytes, size - (long)fragmentBytes * index);
                if (bytes == fragmentBytes)
                {
                    if (isVolatile) il.Emit(OpCodes.Volatile);
                    il.Emit(OpCodes.Unaligned, (byte)1);
                    il.Emit(OpCodes.Ldobj, shape.Fragment);
                    return;
                }
                il.Emit(OpCodes.Ldc_I4, bytes);
                il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(shape.Bits == 256 ? nameof(Vectors.LoadWide) : nameof(Vectors.Load))!);
                if (isVolatile) il.Emit(OpCodes.Call, typeof(Thread).GetMethod(nameof(Thread.MemoryBarrier))!);
                As(typeof(byte), shape.Lane, shape.Bits);
            });
        }
        Release(address);
    }

    /// <summary>Writes the vector on the stack to the address below it, exactly its store size.</summary>
    internal void Write(nint type, VectorShape shape, bool isVolatile)
    {
        long size = types.StoreSize(type);
        LocalBuilder value = Rent(shape.Cil), address = Rent(typeof(nint));
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Stloc, address);
        if (shape.Mask)
        {
            il.Emit(OpCodes.Ldloc, address);
            MaskBits(shape, index =>
            {
                il.Emit(OpCodes.Ldloc, value);
                if (shape.Fragments > 1) il.Emit(OpCodes.Ldfld, shape.Fields[index]);
            });
            il.Emit(OpCodes.Ldc_I4, checked((int)size));
            if (isVolatile) il.Emit(OpCodes.Call, typeof(Thread).GetMethod(nameof(Thread.MemoryBarrier))!);
            il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(nameof(Vectors.StoreBits))!);
        }
        else
        {
            int fragmentBytes = shape.Bits / 8;
            for (int index = 0; index < shape.Fragments; index++)
            {
                il.Emit(OpCodes.Ldloc, address);
                values.Offset((long)fragmentBytes * index);
                il.Emit(OpCodes.Ldloc, value);
                if (shape.Fragments > 1) il.Emit(OpCodes.Ldfld, shape.Fields[index]);
                int bytes = (int)Math.Min(fragmentBytes, size - (long)fragmentBytes * index);
                if (bytes == fragmentBytes)
                {
                    if (isVolatile) il.Emit(OpCodes.Volatile);
                    il.Emit(OpCodes.Unaligned, (byte)1);
                    il.Emit(OpCodes.Stobj, shape.Fragment);
                    continue;
                }
                As(shape.Lane, typeof(byte), shape.Bits);
                il.Emit(OpCodes.Ldc_I4, bytes);
                if (isVolatile) il.Emit(OpCodes.Call, typeof(Thread).GetMethod(nameof(Thread.MemoryBarrier))!);
                il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(shape.Bits == 256 ? nameof(Vectors.StoreWide) : nameof(Vectors.Store))!);
            }
        }
        Release(value);
        Release(address);
    }

    /// <summary>The fields of a vector held as two Vector128 fragments, or null for another type.</summary>
    internal static FieldInfo[]? Halves(Type type)
    {
        if (type.IsGenericType || !type.IsValueType) return null;
        FieldInfo[] fields = type.GetFields();
        return fields.Length == 2 && fields.All(field => field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(Vector128<>)) ? fields : null;
    }

    /// <summary>Reinterprets the vector on the stack as another vector of the same width (CilCompiler.Reinterpretable).</summary>
    internal void Reinterpret(Type from, Type to)
    {
        if (from == to || !CilCompiler.Reinterpretable(from, to)) return;
        Type owner = from.GetGenericTypeDefinition() == typeof(Vector256<>) ? typeof(Vector256) : typeof(Vector128);
        Type source = from.GetGenericArguments()[0], target = to.GetGenericArguments()[0];
        il.Emit(OpCodes.Call, Methods.GetOrAdd((owner, "As", source, target.FullName!), _ =>
            owner.GetMethods().Single(method => method.Name == "As" && method.GetGenericArguments().Length == 2).MakeGenericMethod(source, target)));
    }

    /// <summary>
    /// Converts the vector on the stack to or from a target intrinsic helper's vector type: reinterpreted as the helper's
    /// lanes, and where a value's fragment and the helper's vector differ in width, narrowed to the helper's Vector128
    /// or widened from it. A 256-bit value of two Vector128 fragments (the default width) becomes the helper's Vector256
    /// and back (SV-09).
    /// </summary>
    internal void Convert(Type from, Type to)
    {
        if (Halves(from) is FieldInfo[] parts && to.IsGenericType && to.GetGenericTypeDefinition() == typeof(Vector256<>))
        {
            Type wideLane = to.GetGenericArguments()[0], wideHalf = typeof(Vector128<>).MakeGenericType(wideLane);
            LocalBuilder value = Rent(from);
            il.Emit(OpCodes.Stloc, value);
            foreach (FieldInfo part in parts)
            {
                il.Emit(OpCodes.Ldloca, value);
                il.Emit(OpCodes.Ldfld, part);
                Reinterpret(part.FieldType, wideHalf);
            }
            il.Emit(OpCodes.Call, Lookup(typeof(Vector256), "Create", wideLane, [wideHalf, wideHalf]));
            Release(value);
            return;
        }
        if (Halves(to) is FieldInfo[] fields && from.IsGenericType && from.GetGenericTypeDefinition() == typeof(Vector256<>))
        {
            Type helperLane = from.GetGenericArguments()[0];
            LocalBuilder value = Rent(from), result = Rent(to);
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldloca, result);
            il.Emit(OpCodes.Initobj, to);
            for (int index = 0; index < 2; index++)
            {
                il.Emit(OpCodes.Ldloca, result);
                il.Emit(OpCodes.Ldloc, value);
                il.Emit(OpCodes.Call, Lookup(typeof(Vector256), index == 0 ? "GetLower" : "GetUpper", helperLane, [from]));
                Reinterpret(typeof(Vector128<>).MakeGenericType(helperLane), fields[index].FieldType);
                il.Emit(OpCodes.Stfld, fields[index]);
            }
            il.Emit(OpCodes.Ldloc, result);
            Release(value);
            Release(result);
            return;
        }
        if (CilCompiler.Reinterpretable(from, to))
        {
            Reinterpret(from, to);
            return;
        }
        Type source = from.GetGenericArguments()[0], target = to.GetGenericArguments()[0];
        if (from.GetGenericTypeDefinition() == typeof(Vector256<>))
        {
            il.Emit(OpCodes.Call, Lookup(typeof(Vector256), "GetLower", source, [from]));
            Reinterpret(typeof(Vector128<>).MakeGenericType(source), to);
            return;
        }
        Type half = typeof(Vector128<>).MakeGenericType(target);
        Reinterpret(from, half);
        il.Emit(OpCodes.Call, Lookup(typeof(Vector128), "ToVector256", target, [half]));
    }

    /// <summary>Turns the typed vector on the stack into the bytes a function returns it as (<see cref="TypeSystem.Return"/>).</summary>
    internal void ToBoundary(nint type)
    {
        VectorShape shape = types.Vector(type)!;
        LocalBuilder value = Rent(shape.Cil), bytes = Rent(types.Return(type));
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloca, bytes);
        il.Emit(OpCodes.Initobj, bytes.LocalType);
        il.Emit(OpCodes.Ldloca, bytes);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Ldloc, value);
        Write(type, shape, isVolatile: false);
        il.Emit(OpCodes.Ldloc, bytes);
        Release(value);
        Release(bytes);
    }

    /// <summary>Turns the returned bytes of a vector on the stack into its typed value.</summary>
    internal void FromBoundary(nint type)
    {
        LocalBuilder bytes = Rent(types.Return(type));
        il.Emit(OpCodes.Stloc, bytes);
        il.Emit(OpCodes.Ldloca, bytes);
        il.Emit(OpCodes.Conv_U);
        Read(type, types.Vector(type)!, isVolatile: false);
        Release(bytes);
    }

    /// <summary>Turns the lane bits (bit i for lane i, as a ulong on the stack) into fragment <paramref name="index"/> of a mask.</summary>
    private void MaskFromBits(VectorShape shape, int index)
    {
        if (index > 0)
        {
            il.Emit(OpCodes.Ldc_I4, index * shape.PerFragment);
            il.Emit(OpCodes.Shr_Un);
        }
        il.Emit(OpCodes.Call, typeof(Vectors).GetMethod(shape.LaneBits switch { 8 => nameof(Vectors.Mask8), 16 => nameof(Vectors.Mask16), 32 => nameof(Vectors.Mask32), _ => nameof(Vectors.Mask64) } + (shape.Bits == 256 ? "Wide" : ""))!);
    }

    /// <summary>Pushes the lanes of a mask as bits of a ulong, bit i for lane i and zero above the last lane.</summary>
    private void MaskBits(VectorShape shape, Action<int> fragment)
    {
        for (int index = 0; index < shape.Fragments; index++)
        {
            fragment(index);
            il.Emit(OpCodes.Call, Api(shape.Bits, "ExtractMostSignificantBits", shape.Lane, V(shape.Lane, shape.Bits)));
            il.Emit(OpCodes.Conv_U8);
            if (index > 0)
            {
                il.Emit(OpCodes.Ldc_I4, index * shape.PerFragment);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Or);
            }
        }
        if (shape.Lanes < 64)
        {
            il.Emit(OpCodes.Ldc_I8, (1L << shape.Lanes) - 1);
            il.Emit(OpCodes.And);
        }
    }

    // ---- Masks ----

    /// <summary>The shape a comparison produces: lanes of the compared width, all ones or zero.</summary>
    private VectorShape NaturalMask(nint compare)
    {
        VectorShape operand = Shape(Llvm.LLVMGetOperand(compare, 0));
        return types.Shape(operand.Lanes, IntegerLane(operand.Lane), mask: true);
    }

    private static bool IsCompare(nint value) => Llvm.LLVMIsAInstruction(value) != 0 && Llvm.LLVMGetInstructionOpcode(value) is 42 or 43;

    /// <summary>
    /// Pushes fragment <paramref name="index"/> of the mask <paramref name="mask"/> in shape <paramref name="want"/> (the same
    /// lanes, another lane width). A comparison whose own lanes have that width is computed again from its operands rather
    /// than converted from its stored form: comparisons are pure and their operands are locals, so a vector compare and
    /// select of 256 bits stay two fragments of the compared width.
    /// </summary>
    private void LoadMask(nint mask, VectorShape want, int index)
    {
        VectorShape stored = Shape(mask);
        if (IsConstant(mask))
        {
            ConstantFragment(mask, want with { Mask = true }, index);
            return;
        }
        if (stored.LaneBits == want.LaneBits)
        {
            Fragment(mask, index);
            return;
        }
        if (IsCompare(mask) && NaturalMask(mask).LaneBits == want.LaneBits)
        {
            CompareFragment(mask, index);
            return;
        }
        Resize(stored, want, fragment => Fragment(mask, fragment), index, signed: true);
    }

    // ---- Lane width changes ----

    /// <summary>
    /// Pushes fragment <paramref name="index"/> of shape <paramref name="to"/> from the fragments <paramref name="source"/>
    /// pushes in shape <paramref name="from"/>, which has the same lanes at another width: integers are truncated or
    /// extended (with their sign when <paramref name="signed"/>), floats widened to doubles or doubles narrowed to floats.
    /// With <paramref name="saturate"/>, integers narrow to the nearest value of the narrower type, signed or unsigned.
    /// Each step runs on fragments of the result's width, the source viewed in it (<see cref="Part"/>): a Vector128
    /// widened to a Vector256 is AVX2's vpmovsx or vpmovzx of the whole, a Vector256 narrowed to a Vector128 packs its
    /// halves.
    /// </summary>
    private void Resize(VectorShape from, VectorShape to, Action<int> source, int index, bool signed, bool saturate = false)
    {
        bool floating = from.Lane == typeof(float) || from.Lane == typeof(double);
        int bits = to.Bits;
        if (from.LaneBits == to.LaneBits)
        {
            source(index);
            As(from.Lane, to.Lane, bits);
            return;
        }
        Type Lane(int laneBits) => floating ? laneBits == 32 ? typeof(float) : typeof(double) : signed ? Signed(laneBits) : Unsigned(Signed(laneBits));
        void Source(int fragment)
        {
            Part(from, source, bits, fragment);
            As(from.Lane, Lane(from.LaneBits), bits);
        }
        if (to.LaneBits < from.LaneBits)
        {
            int levels = System.Numerics.BitOperations.Log2((uint)(from.LaneBits / to.LaneBits));
            Narrow(levels, index);
            As(Lane(to.LaneBits), to.Lane, bits);

            void Narrow(int level, int fragment)
            {
                if (level == 0)
                {
                    Source(fragment);
                    return;
                }
                Type lane = Lane(from.LaneBits >> (level - 1));
                Narrow(level - 1, 2 * fragment);
                if (bits == 128 && from.Bits == 128 && (2 * fragment + 1) << (level - 1) >= from.Fragments)
                {
                    // Zeros above the source's fragments: the lower half alone, xtn on ARM64, where Narrow with a zero
                    // vector is xtn, movi and xtn2 (SV-36).
                    il.Emit(OpCodes.Call, Helper(saturate ? nameof(Vectors.NarrowWithSaturationLower) : nameof(Vectors.NarrowLower), null, V(lane, 128)));
                    return;
                }
                Narrow(level - 1, 2 * fragment + 1);
                il.Emit(OpCodes.Call, Api(bits, saturate ? "NarrowWithSaturation" : "Narrow", null, V(lane, bits), V(lane, bits)));
            }
        }
        else
        {
            int levels = System.Numerics.BitOperations.Log2((uint)(to.LaneBits / from.LaneBits));
            if (!floating && levels >= 2 && index % (1 << levels) == 0)
            {
                // The lowest lanes of a fragment widened by two or three steps at once: one pmovzx or pmovsx (SV-29).
                Source(index >> levels);
                il.Emit(OpCodes.Call, Helper(to.LaneBits == 32 ? nameof(Vectors.WidenLowest32) : nameof(Vectors.WidenLowest64), null, V(Lane(from.LaneBits), bits)));
                As(Lane(to.LaneBits), to.Lane, bits);
                return;
            }
            Widen(levels, index);
            As(Lane(to.LaneBits), to.Lane, bits);

            void Widen(int level, int fragment)
            {
                if (level == 0)
                {
                    Source(fragment);
                    return;
                }
                Widen(level - 1, fragment / 2);
                Type lane = Lane(from.LaneBits << (level - 1));
                il.Emit(OpCodes.Call, Api(bits, fragment % 2 == 0 ? "WidenLower" : "WidenUpper", null, V(lane, bits)));
            }
        }
    }

    // ---- Instructions ----

    internal void Binary(nint value, int opcode)
    {
        nint left = Llvm.LLVMGetOperand(value, 0), right = Llvm.LLVMGetOperand(value, 1);
        VectorShape shape = Shape(value);
        if (shape.Mask)
        {
            string logic = opcode switch { 23 or 12 => "BitwiseAnd", 24 => "BitwiseOr", 25 or 8 or 10 => "Xor", _ => throw new NotSupportedException($"i1 vector operation: {Llvm.Print(value)}") };
            Build(shape, index =>
            {
                Fragment(left, index);
                Fragment(right, index);
                Call(logic, shape.Lane, 2, shape.Bits);
            });
            return;
        }
        if (opcode is 14 or 15 or 17 or 18 or 19)
        {
            // No SIMD instruction divides integers, and a padding lane must not divide by zero: lane by lane, as scalars.
            Type lane = opcode is 14 or 17 ? Unsigned(shape.Lane) : shape.Lane;
            MethodInfo helper = Helper(opcode is 14 or 15 ? nameof(Vectors.Divide) : nameof(Vectors.Remainder), lane, V(lane, shape.Bits), V(lane, shape.Bits), typeof(int));
            Build(shape, index =>
            {
                Fragment(left, index);
                As(shape.Lane, lane, shape.Bits);
                Fragment(right, index);
                As(shape.Lane, lane, shape.Bits);
                il.Emit(OpCodes.Ldc_I4, Math.Min(shape.PerFragment, shape.Lanes - index * shape.PerFragment));
                il.Emit(OpCodes.Call, helper);
                As(lane, shape.Lane, shape.Bits);
            });
            return;
        }
        if (opcode is 20 or 21 or 22)
        {
            Type lane = opcode == 21 ? Unsigned(shape.Lane) : shape.Lane;
            string name = opcode switch { 20 => "ShiftLeft", 21 => "ShiftRightLogical", _ => "ShiftRightArithmetic" };
            if (SplatScalar(right) is nint count)
            {
                // A constant count is an immediate at each shift (pslld xmm, 16): through a local, RyuJIT picks the form
                // that takes the count in a register, from memory, before it propagates the constant (SV-27).
                int? constant = ConstantCount(count);
                LocalBuilder? amount = null;
                if (constant is null)
                {
                    amount = Rent(typeof(int));
                    LoadLaneScalar(count);
                    if (shape.LaneBits == 64) il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Stloc, amount);
                }
                Build(shape, index =>
                {
                    Fragment(left, index);
                    As(shape.Lane, lane, shape.Bits);
                    if (amount is null) il.Emit(OpCodes.Ldc_I4, constant!.Value);
                    else il.Emit(OpCodes.Ldloc, amount);
                    il.Emit(OpCodes.Call, Api(shape.Bits, name, null, V(lane, shape.Bits), typeof(int)));
                    As(lane, shape.Lane, shape.Bits);
                });
                if (amount is not null) Release(amount);
                return;
            }
            if (opcode == 20 && shape.LaneBits is 16 or 32 && Multipliers(right, shape.LaneBits) is long[] multipliers)
            {
                // A shift left by a constant count per lane multiplies by that power of two, as LLVM's x86 backend
                // computes it (pmullw, pmulld): one instruction on every host, where the counts would go lane by lane.
                Build(shape, index =>
                {
                    Fragment(left, index);
                    for (int lane = 0; lane < shape.PerFragment; lane++)
                        Scalar(shape.Lane, index * shape.PerFragment + lane < multipliers.Length ? multipliers[index * shape.PerFragment + lane] : 0);
                    il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, Enumerable.Repeat(shape.Lane, shape.PerFragment).ToArray()));
                    Call("Multiply", shape.Lane, 2, shape.Bits);
                });
                return;
            }
            MethodInfo helper = Helper(name, lane, V(lane, shape.Bits), V(lane, shape.Bits));
            Build(shape, index =>
            {
                Fragment(left, index);
                As(shape.Lane, lane, shape.Bits);
                Fragment(right, index);
                As(shape.Lane, lane, shape.Bits);
                il.Emit(OpCodes.Call, helper);
                As(lane, shape.Lane, shape.Bits);
            });
            return;
        }
        if (opcode == 12 && HalfSigns(value) is nint signs)
        {
            // The sign of each half of the lanes spread over it (SV-39): one arithmetic shift of the halves, sshr on ARM64
            // as native AArch64's cmlt, psraw or psrad on x64, and a comparison with zero for bytes, where it was a shift, an
            // and and a multiplication. The and and the shift emit nothing (Fused).
            Type half = Signed(shape.LaneBits / 2);
            Build(shape, index =>
            {
                Fragment(signs, index);
                As(shape.Lane, half, shape.Bits);
                if (half == typeof(sbyte))
                {
                    Zero(half, shape.Bits);
                    Call("LessThan", half, 2, shape.Bits);
                }
                else
                {
                    il.Emit(OpCodes.Ldc_I4, shape.LaneBits / 2 - 1);
                    il.Emit(OpCodes.Call, Api(shape.Bits, "ShiftRightArithmetic", null, V(half, shape.Bits), typeof(int)));
                }
                As(half, shape.Lane, shape.Bits);
            });
            return;
        }
        if (Widening(value) is var (narrowLeft, narrowRight, signed))
        {
            // Both extensions and the operation in one AdvSimd instruction on ARM64 (SV-37); other hosts add the extensions
            // as before, which stay where they are, so that x64 folds each narrow load into its pmovzx.
            VectorShape narrow = Shape(narrowLeft);
            int ratio = shape.LaneBits / narrow.LaneBits;
            Type lane = signed ? Signed(narrow.LaneBits) : Unsigned(Signed(narrow.LaneBits)), wide = signed ? Signed(shape.LaneBits) : Unsigned(Signed(shape.LaneBits));
            MethodInfo helper = Helper((opcode == 8 ? "AddWidening" : "SubtractWidening") + shape.LaneBits, null, V(lane, 128), V(lane, 128), typeof(int), V(wide, 128), V(wide, 128));
            Build(shape, index =>
            {
                Fragment(narrowLeft, index / ratio);
                As(narrow.Lane, lane, 128);
                Fragment(narrowRight, index / ratio);
                As(narrow.Lane, lane, 128);
                il.Emit(OpCodes.Ldc_I4, index % ratio);
                Fragment(left, index);
                As(shape.Lane, wide, 128);
                Fragment(right, index);
                As(shape.Lane, wide, 128);
                il.Emit(OpCodes.Call, helper);
                As(wide, shape.Lane, 128);
            });
            return;
        }
        string operation = opcode switch
        {
            8 or 9 => "Add",
            10 or 11 => "Subtract",
            12 or 13 => "Multiply",
            16 => "Divide",
            23 => "BitwiseAnd",
            24 => "BitwiseOr",
            25 => "Xor",
            _ => throw new NotSupportedException($"Vector operation: {Llvm.Print(value)}")
        };
        Build(shape, index =>
        {
            Fragment(left, index);
            Fragment(right, index);
            Call(operation, shape.Lane, 2, shape.Bits);
        });
    }

    /// <summary>
    /// An add or subtract of two extensions of one narrow vector type, both zext or both sext, to twice its lane width (8
    /// to 32 bits) or four times (bytes): the narrow operands and whether they are signed, or null. AdvSimd computes it in
    /// one instruction (uaddl, usubl, saddl, ssubl and the upper forms), where each extension was an uxtl or sxtl (SV-37).
    /// </summary>
    private (nint Left, nint Right, bool Signed)? Widening(nint binary)
    {
        if (Llvm.LLVMGetInstructionOpcode(binary) is not (8 or 10)) return null;
        nint left = Llvm.LLVMGetOperand(binary, 0), right = Llvm.LLVMGetOperand(binary, 1);
        if (Llvm.LLVMIsAInstruction(left) == 0 || Llvm.LLVMIsAInstruction(right) == 0) return null;
        int opcode = Llvm.LLVMGetInstructionOpcode(left);
        if (opcode is not (31 or 32) || Llvm.LLVMGetInstructionOpcode(right) != opcode) return null;
        nint narrowLeft = Llvm.LLVMGetOperand(left, 0), narrowRight = Llvm.LLVMGetOperand(right, 0);
        if (Llvm.LLVMTypeOf(narrowLeft) != Llvm.LLVMTypeOf(narrowRight) || types.Vector(Llvm.LLVMTypeOf(narrowLeft)) is not { Mask: false } from ||
            types.Vector(Llvm.LLVMTypeOf(binary)) is not { Mask: false } to || from.Bits != 128 || to.Bits != 128)
            return null;
        return to.LaneBits == 2 * from.LaneBits || to.LaneBits == 4 * from.LaneBits && from.LaneBits == 8 ? (narrowLeft, narrowRight, opcode == 32) : null;
    }

    /// <summary>
    /// The x of mul(and(lshr(x, h - 1), 1 | 1 &lt;&lt; h), (1 &lt;&lt; h) - 1) in lanes of 2h bits, or null. The shift
    /// and the and leave the sign bit of each h-bit half of x in its lowest bit, and the multiplication spreads it over
    /// the half, so each half of the product is all ones where that half of x is negative (x264's abs2), which native
    /// AArch64 code computes as one cmlt (SV-39).
    /// </summary>
    private nint? HalfSigns(nint multiply)
    {
        if (Llvm.LLVMGetInstructionOpcode(multiply) != 12 || types.Vector(Llvm.LLVMTypeOf(multiply)) is not { Mask: false } shape || shape.LaneBits < 16)
            return null;
        int half = shape.LaneBits / 2;
        nint and = Llvm.LLVMGetOperand(multiply, 0);
        if (!SplatOf(Llvm.LLVMGetOperand(multiply, 1), (1UL << half) - 1) || Llvm.LLVMIsAInstruction(and) == 0 || Llvm.LLVMGetInstructionOpcode(and) != 23)
            return null;
        for (uint operand = 0; operand < 2; operand++)
        {
            nint shift = Llvm.LLVMGetOperand(and, operand);
            if (SplatOf(Llvm.LLVMGetOperand(and, 1 - operand), 1UL | 1UL << half) && Llvm.LLVMIsAInstruction(shift) != 0 &&
                Llvm.LLVMGetInstructionOpcode(shift) == 21 && SplatOf(Llvm.LLVMGetOperand(shift, 1), (ulong)half - 1))
                return Llvm.LLVMGetOperand(shift, 0);
        }
        return null;
    }

    /// <summary>Whether a vector is a splat of the constant, its undefined lanes aside; the constants asked for are
    /// positive in their lanes.</summary>
    private static bool SplatOf(nint vector, ulong value) =>
        SplatScalar(vector) is nint scalar && Llvm.LLVMIsAConstantInt(scalar) != 0 && (ulong)Llvm.LLVMConstIntGetSExtValue(scalar) == value;

    /// <summary>The values an instruction's lowering reads besides its operands, which must stay in their locals until
    /// it (FunctionEmitter.ShareFunctionLocals): a widening add's narrow operands, the x of <see cref="HalfSigns"/>.</summary>
    internal IEnumerable<nint> Reads(nint instruction)
    {
        if (Widening(instruction) is var (left, right, _))
        {
            yield return left;
            yield return right;
        }
        if (HalfSigns(instruction) is nint signs) yield return signs;
    }

    /// <summary>Whether an instruction is computed in its one user's lowering from its own operands, and so emits nothing
    /// itself, as a chained insertelement does: the and and the shift of <see cref="HalfSigns"/>.</summary>
    internal bool Fused(nint value)
    {
        nint use = Llvm.LLVMGetFirstUse(value);
        if (use == 0 || Llvm.LLVMGetNextUse(use) != 0) return false;
        nint user = Llvm.LLVMGetUser(use);
        return Llvm.LLVMGetInstructionOpcode(value) switch
        {
            23 => HalfSigns(user) is not null,
            21 => Llvm.LLVMGetInstructionOpcode(user) == 23 && Fused(user),
            _ => false
        };
    }

    /// <summary>The scalar every lane of a splat holds: a constant vector with equal lanes, or the insertelement and
    /// zero-mask shufflevector LLVM writes for a splat of a variable. Null for other vectors.</summary>
    private static nint? SplatScalar(nint vector)
    {
        if (IsConstant(vector))
        {
            // A zero vector stands for its own zero lane, which LoadLaneScalar loads as 0.
            if (Llvm.LLVMIsNull(vector) != 0) return vector;
            // A poison or undef lane may take the value of the others, as the SLP vectorizer's partial splats need
            // (<poison, poison, 1, 1>).
            uint lanes = Llvm.LLVMGetVectorSize(Llvm.LLVMTypeOf(vector));
            nint first = 0;
            for (uint lane = 0; lane < lanes; lane++)
            {
                nint element = Llvm.LLVMGetAggregateElement(vector, lane);
                if (element != 0 && (Llvm.LLVMIsUndef(element) != 0 || Llvm.LLVMIsPoison(element) != 0)) continue;
                if (element == 0 || Llvm.LLVMIsAConstantInt(element) == 0) return null;
                if (first == 0) first = element;
                else if (Llvm.LLVMConstIntGetSExtValue(element) != Llvm.LLVMConstIntGetSExtValue(first)) return null;
            }
            return first == 0 ? null : first;
        }
        if (Llvm.LLVMIsAInstruction(vector) == 0 || Llvm.LLVMGetInstructionOpcode(vector) != 52) return null;
        uint count = Llvm.LLVMGetNumMaskElements(vector);
        int selected = -1;
        for (uint lane = 0; lane < count; lane++)
        {
            int element = Llvm.LLVMGetMaskValue(vector, lane);
            if (element < 0) continue;
            if (selected < 0) selected = element;
            else if (element != selected) return null;
        }
        nint source = Llvm.LLVMGetOperand(vector, 0);
        if (selected < 0 || Llvm.LLVMIsAInstruction(source) == 0 || Llvm.LLVMGetInstructionOpcode(source) != 51) return null;
        nint position = Llvm.LLVMGetOperand(source, 2);
        return Llvm.LLVMIsAConstantInt(position) != 0 && Llvm.LLVMConstIntGetSExtValue(position) == selected ? Llvm.LLVMGetOperand(source, 1) : null;
    }

    /// <summary>Whether a vector's lanes past its own in its one fragment are zero: a load of fewer bytes than a fragment.</summary>
    private bool ZeroAbove(nint value, VectorShape shape) =>
        shape.Fragments == 1 && Llvm.LLVMIsAInstruction(value) != 0 && Llvm.LLVMGetInstructionOpcode(value) == 27 &&
        types.StoreSize(Llvm.LLVMTypeOf(value)) < shape.Bits / 8;

    /// <summary>The powers of two of a constant vector of shift counts below the lane width (1 for an undefined lane), or
    /// null for another count.</summary>
    private static long[]? Multipliers(nint counts, int width)
    {
        if (!IsConstant(counts) || Llvm.LLVMIsNull(counts) != 0) return null;
        long[] multipliers = new long[Llvm.LLVMGetVectorSize(Llvm.LLVMTypeOf(counts))];
        for (int lane = 0; lane < multipliers.Length; lane++)
        {
            nint element = Llvm.LLVMGetAggregateElement(counts, (uint)lane);
            if (element != 0 && (Llvm.LLVMIsUndef(element) != 0 || Llvm.LLVMIsPoison(element) != 0))
            {
                multipliers[lane] = 1;
                continue;
            }
            if (element == 0 || Llvm.LLVMIsAConstantInt(element) == 0) return null;
            long count = Llvm.LLVMConstIntGetSExtValue(element);
            if (count < 0 || count >= width) return null;
            multipliers[lane] = 1L << (int)count;
        }
        return multipliers;
    }

    /// <summary>The count a splat's scalar (from <see cref="SplatScalar"/>) is when it is a constant, else null.</summary>
    private static int? ConstantCount(nint scalar) =>
        TypeSystem.Kind(Llvm.LLVMTypeOf(scalar)) == 13 ? 0 :
        Llvm.LLVMIsAConstantInt(scalar) != 0 ? unchecked((int)Llvm.LLVMConstIntGetSExtValue(scalar)) : null;

    /// <summary>Pushes a lane scalar (a constant vector's element or a splatted variable) as its CIL value.</summary>
    private void LoadLaneScalar(nint scalar)
    {
        if (Llvm.LLVMTypeOf(scalar) is nint type && TypeSystem.Kind(type) == 13)
        {
            Scalar(typeof(int), 0);
            return;
        }
        values.Load(scalar);
    }

    internal void Negate(nint value)
    {
        VectorShape shape = Shape(value);
        Build(shape, index =>
        {
            Fragment(Llvm.LLVMGetOperand(value, 0), index);
            Scalar(shape.Lane, shape.Lane == typeof(float) ? int.MinValue : long.MinValue);
            il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, shape.Lane));
            Call("Xor", shape.Lane, 2, shape.Bits);
        });
    }

    internal void Compare(nint value)
    {
        VectorShape result = Shape(value), natural = NaturalMask(value);
        Build(result, index =>
        {
            if (natural.LaneBits == result.LaneBits) CompareFragment(value, index);
            else Resize(natural, result, fragment => CompareFragment(value, fragment), index, signed: true);
        });
    }

    /// <summary>Pushes fragment <paramref name="index"/> of a vector comparison in its natural shape (<see cref="NaturalMask"/>).</summary>
    private void CompareFragment(nint value, int index)
    {
        nint left = Llvm.LLVMGetOperand(value, 0), right = Llvm.LLVMGetOperand(value, 1);
        VectorShape operand = Shape(left);
        Type mask = IntegerLane(operand.Lane);
        if (Llvm.LLVMGetInstructionOpcode(value) == 42)
        {
            int predicate = Llvm.LLVMGetICmpPredicate(value);
            Type lane = predicate is >= 34 and <= 37 ? Unsigned(operand.Lane) : operand.Lane;
            Fragment(left, index);
            As(operand.Lane, lane, operand.Bits);
            Fragment(right, index);
            As(operand.Lane, lane, operand.Bits);
            Call(predicate switch
            {
                32 or 33 => "Equals",
                34 or 38 => "GreaterThan",
                35 or 39 => "GreaterThanOrEqual",
                36 or 40 => "LessThan",
                _ => "LessThanOrEqual"
            }, lane, 2, operand.Bits);
            if (predicate == 33) Call("OnesComplement", lane, 1, operand.Bits);
            As(lane, mask, operand.Bits);
            return;
        }
        int floating = Llvm.LLVMGetFCmpPredicate(value);
        Type type = operand.Lane;
        switch (floating)
        {
            case 0:
                Zero(mask, operand.Bits);
                return;
            case 15:
                AllBitsSet(mask, operand.Bits);
                return;
            case 7 or 8:
                // ord: each operand equals itself; uno is its complement.
                Fragment(left, index);
                Fragment(left, index);
                Call("Equals", type, 2, operand.Bits);
                Fragment(right, index);
                Fragment(right, index);
                Call("Equals", type, 2, operand.Bits);
                Call("BitwiseAnd", type, 2, operand.Bits);
                break;
            case 6 or 9:
                // one: less or greater, which is false for NaN; ueq is its complement.
                Fragment(left, index);
                Fragment(right, index);
                Call("LessThan", type, 2, operand.Bits);
                Fragment(left, index);
                Fragment(right, index);
                Call("GreaterThan", type, 2, operand.Bits);
                Call("BitwiseOr", type, 2, operand.Bits);
                break;
            default:
                // The ordered predicates are the IEEE comparisons, false when either operand is NaN; each unordered one
                // is the complement of the ordered opposite (ugt = !ole, une = !oeq).
                Fragment(left, index);
                Fragment(right, index);
                Call(floating switch
                {
                    1 or 14 => "Equals",
                    2 or 13 => "GreaterThan",
                    3 or 12 => "GreaterThanOrEqual",
                    4 or 11 => "LessThan",
                    _ => "LessThanOrEqual"
                }, type, 2, operand.Bits);
                break;
        }
        if (floating is 8 or 9 or >= 10 and <= 14) Call("OnesComplement", type, 1, operand.Bits);
        As(type, mask, operand.Bits);
    }

    /// <summary>A select on a vector condition: ConditionalSelect with the mask at the selected lanes' width.</summary>
    internal void Select(nint value)
    {
        nint condition = Llvm.LLVMGetOperand(value, 0), whenTrue = Llvm.LLVMGetOperand(value, 1), whenFalse = Llvm.LLVMGetOperand(value, 2);
        VectorShape shape = Shape(value);
        VectorShape mask = shape.Mask ? shape : types.Shape(shape.Lanes, IntegerLane(shape.Lane), mask: true);
        Build(shape, index =>
        {
            LoadMask(condition, mask, index);
            As(mask.Lane, shape.Lane, shape.Bits);
            Fragment(whenTrue, index);
            Fragment(whenFalse, index);
            Call("ConditionalSelect", shape.Lane, 3, shape.Bits);
        });
    }

    internal void Cast(nint value, int opcode)
    {
        nint source = Llvm.LLVMGetOperand(value, 0);
        nint sourceType = Llvm.LLVMTypeOf(source), destinationType = Llvm.LLVMTypeOf(value);
        VectorShape? from = types.Vector(sourceType), to = types.Vector(destinationType);
        if (opcode == 41)
        {
            Bitcast(source, from, to, sourceType, destinationType);
            return;
        }
        if (from is null || to is null) throw new NotSupportedException($"Vector cast: {Llvm.Print(value)}");
        switch (opcode)
        {
            case 30 when to.Mask:
                // trunc to i1: the low bit of each lane.
                VectorShape bit = types.Shape(from.Lanes, from.Lane, mask: true);
                Build(to, index => Resize(bit, to, fragment =>
                {
                    Fragment(source, fragment);
                    Scalar(from.Lane, 1);
                    il.Emit(OpCodes.Call, Api(from.Bits, "Create", null, from.Lane));
                    Call("BitwiseAnd", from.Lane, 2, from.Bits);
                    Scalar(from.Lane, 1);
                    il.Emit(OpCodes.Call, Api(from.Bits, "Create", null, from.Lane));
                    Call("Equals", from.Lane, 2, from.Bits);
                }, index, signed: true));
                return;
            case 31 or 32 when from.Mask:
                Build(to, index =>
                {
                    LoadMask(source, types.Shape(to.Lanes, to.Lane, mask: true), index);
                    if (opcode == 31)
                    {
                        Scalar(to.Lane, 1);
                        il.Emit(OpCodes.Call, Api(to.Bits, "Create", null, to.Lane));
                        Call("BitwiseAnd", to.Lane, 2, to.Bits);
                    }
                });
                return;
            case 30 or 31 or 32 or 39 or 40 or 60 or 69:
                Build(to, index => Resize(from, to, fragment => Fragment(source, fragment), index, signed: opcode == 32));
                return;
            case 37 or 38:
                Build(to, index => Resize(from, to, fragment => Fragment(source, fragment), index, signed: true));
                return;
            case 33 or 34:
                FloatToInteger(source, from, to, signed: opcode == 34);
                return;
            case 35 or 36:
                IntegerToFloat(source, from, to, signed: opcode == 36);
                return;
        }
        throw new NotSupportedException($"Vector cast: {Llvm.Print(value)}");
    }

    /// <summary>fptosi and fptoui: converted at the source's width (Vector128's conversions saturate, and an out-of-range
    /// input is poison in LLVM, as for scalars, BE-12), float widened to double first for 64-bit results, then truncated
    /// or extended to the result's width.</summary>
    private void FloatToInteger(nint source, VectorShape from, VectorShape to, bool signed, bool saturate = false)
    {
        // llvm.fptosi.sat and fptoui.sat saturate at the result's width: the conversion saturates at its own width (NaN
        // to zero, as LLVM defines), the narrowing at the result's, both unsigned for fptoui.sat.
        VectorShape wide = to.LaneBits == 64 && from.Lane == typeof(float) ? types.Shape(from.Lanes, typeof(double), mask: false) : from;
        bool unsignedConversion = !signed && (saturate || to.LaneBits >= wide.LaneBits);
        Type converted = wide.Lane == typeof(float) ? unsignedConversion ? typeof(uint) : typeof(int) : unsignedConversion ? typeof(ulong) : typeof(long);
        string conversion = converted == typeof(int) ? "ConvertToInt32" : converted == typeof(uint) ? "ConvertToUInt32" : converted == typeof(long) ? "ConvertToInt64" : "ConvertToUInt64";
        VectorShape integers = types.Shape(from.Lanes, Signed(wide.LaneBits), mask: false);
        Build(to, index => Resize(integers, to, fragment =>
        {
            Resize(from, wide, part => Fragment(source, part), fragment, signed: true);
            il.Emit(OpCodes.Call, Api(wide.Bits, conversion, null, V(wide.Lane, wide.Bits)));
            As(converted, integers.Lane, wide.Bits);
        }, index, signed, saturate));
    }

    /// <summary>sitofp and uitofp: integers extended to the result's width and converted, which is exact; 64-bit integers
    /// to float lane by lane, because converting through double would round twice.</summary>
    private void IntegerToFloat(nint source, VectorShape from, VectorShape to, bool signed)
    {
        if (from.LaneBits == 64 && to.Lane == typeof(float))
        {
            MethodInfo helper = typeof(Vectors).GetMethod((signed ? nameof(Vectors.SignedToSingle) : nameof(Vectors.UnsignedToSingle)) + (to.Bits == 256 ? "Wide" : ""))!;
            Build(to, index =>
            {
                // Two 64-bit fragments of the result's width give one fragment of floats.
                for (int part = 0; part < 2; part++) Part(from, fragment => Fragment(source, fragment), to.Bits, 2 * index + part);
                il.Emit(OpCodes.Call, helper);
            });
            return;
        }
        VectorShape integers = types.Shape(from.Lanes, Signed(to.LaneBits), mask: false);
        Type lane = signed ? integers.Lane : Unsigned(integers.Lane);
        Build(to, index =>
        {
            Resize(from, integers, fragment => Fragment(source, fragment), index, signed);
            As(integers.Lane, lane, to.Bits);
            il.Emit(OpCodes.Call, Api(to.Bits, to.Lane == typeof(float) ? "ConvertToSingle" : "ConvertToDouble", null, V(lane, to.Bits)));
        });
    }

    private void Bitcast(nint source, VectorShape? from, VectorShape? to, nint sourceType, nint destinationType)
    {
        if (from is { Mask: false } && to is { Mask: false } && from.Fragments == to.Fragments && from.Lanes * from.LaneBits == to.Lanes * to.LaneBits)
        {
            Build(to, index =>
            {
                Fragment(source, index);
                As(from.Lane, to.Lane, to.Bits);
            });
            return;
        }
        if (from is { Mask: true } && TypeSystem.Kind(destinationType) == 8)
        {
            MaskBits(from, index => Fragment(source, index));
            if (TypeSystem.Width(destinationType) <= 32) il.Emit(OpCodes.Conv_I4);
            return;
        }
        if (to is { Mask: true } && TypeSystem.Kind(sourceType) == 8)
        {
            LocalBuilder bits = Rent(typeof(ulong));
            values.Load(source);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Stloc, bits);
            Build(to, index =>
            {
                il.Emit(OpCodes.Ldloc, bits);
                MaskFromBits(to, index);
            });
            Release(bits);
            return;
        }
        // Between a vector and a scalar of the same size, or vectors fragmented differently: through memory, where both
        // have LLVM's layout.
        long size = Math.Max(types.Size(sourceType), types.Size(destinationType));
        int fragmentBytes = types.FragmentBits / 8;
        VectorShape buffer = types.Shape(checked((int)((size + fragmentBytes - 1) / fragmentBytes * fragmentBytes)), typeof(sbyte), mask: false);
        LocalBuilder memory = Rent(buffer.Cil);
        il.Emit(OpCodes.Ldloca, memory);
        il.Emit(OpCodes.Conv_U);
        values.Load(source);
        values.StoreMemory(sourceType);
        il.Emit(OpCodes.Ldloca, memory);
        il.Emit(OpCodes.Conv_U);
        values.ReadMemory(destinationType);
        Release(memory);
    }

    internal void Extract(nint value)
    {
        nint vector = Llvm.LLVMGetOperand(value, 0), position = Llvm.LLVMGetOperand(value, 1);
        VectorShape shape = Shape(vector);
        Type lane = shape.Mask ? shape.Lane : shape.LaneBits < 32 ? Unsigned(shape.Lane) : shape.Lane;
        if (Llvm.LLVMIsAConstantInt(position) != 0)
        {
            long index = Llvm.LLVMConstIntGetSExtValue(position);
            if ((ulong)index >= (ulong)shape.Lanes)
            {
                values.Zero(Llvm.LLVMTypeOf(value));
                return;
            }
            Fragment(vector, (int)(index / shape.PerFragment));
            As(shape.Lane, lane, shape.Bits);
            il.Emit(OpCodes.Ldc_I4, (int)(index % shape.PerFragment));
            il.Emit(OpCodes.Call, Api(shape.Bits, "GetElement", lane, V(lane, shape.Bits), typeof(int)));
        }
        else
        {
            LocalBuilder copy = Rent(shape.Cil);
            values.Load(vector);
            il.Emit(OpCodes.Stloc, copy);
            il.Emit(OpCodes.Ldloca, copy);
            il.Emit(OpCodes.Conv_U);
            LaneOffset(position, shape);
            il.Emit(OpCodes.Ldobj, lane);
            Release(copy);
        }
        if (shape.Mask)
        {
            il.Emit(OpCodes.Ldc_I4_1);
            if (shape.LaneBits == 64) il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.And);
            if (shape.LaneBits == 64) il.Emit(OpCodes.Conv_I4);
        }
        else if (TypeSystem.Kind(Llvm.LLVMTypeOf(value)) == 12)
            il.Emit(OpCodes.Conv_I);
    }

    /// <summary>
    /// Whether an insertelement at a constant lane only feeds the next one of the same block, which builds the vector
    /// with the lanes of the whole chain (<see cref="Insert"/>); it emits nothing itself. Without SSE4.1, as baseline
    /// NativeAOT on x64 compiles, WithElement of a 32-bit lane goes through memory, and a chain of them stalls each
    /// store's forwarding (perlin's vectorized loop as NativeAOT: 2.9 s, 0.83 s with x86-64-v3), while Create of the
    /// lanes is a few register instructions on every host.
    /// </summary>
    internal static bool Chained(nint value)
    {
        if (Llvm.LLVMIsAConstantInt(Llvm.LLVMGetOperand(value, 2)) == 0) return false;
        nint use = Llvm.LLVMGetFirstUse(value);
        if (use == 0 || Llvm.LLVMGetNextUse(use) != 0) return false;
        nint user = Llvm.LLVMGetUser(use);
        return Llvm.LLVMIsAInstruction(user) != 0 && Llvm.LLVMGetInstructionOpcode(user) == 51 && Llvm.LLVMGetOperand(user, 0) == value &&
            Llvm.LLVMIsAConstantInt(Llvm.LLVMGetOperand(user, 2)) != 0 && Llvm.LLVMGetInstructionParent(user) == Llvm.LLVMGetInstructionParent(value);
    }

    internal void Insert(nint value)
    {
        nint vector = Llvm.LLVMGetOperand(value, 0), element = Llvm.LLVMGetOperand(value, 1), position = Llvm.LLVMGetOperand(value, 2);
        VectorShape shape = Shape(value);
        if (Llvm.LLVMIsAConstantInt(position) != 0)
        {
            // The lanes of the chain this insertelement ends, the last insert of a lane winning, and the vector it starts from.
            var lanes = new nint[shape.Lanes];
            for (nint current = value; ; current = vector)
            {
                long index = Llvm.LLVMConstIntGetSExtValue(Llvm.LLVMGetOperand(current, 2));
                if ((ulong)index < (ulong)shape.Lanes && lanes[index] == 0) lanes[index] = Llvm.LLVMGetOperand(current, 1);
                vector = Llvm.LLVMGetOperand(current, 0);
                if (Llvm.LLVMIsAInstruction(vector) == 0 || Llvm.LLVMGetInstructionOpcode(vector) != 51 || !Chained(vector)) break;
            }
            bool fresh = Llvm.LLVMIsUndef(vector) != 0 || Llvm.LLVMIsPoison(vector) != 0 || Llvm.LLVMIsNull(vector) != 0;
            Build(shape, fragment =>
            {
                int first = fragment * shape.PerFragment;
                if (fresh)
                {
                    for (int lane = first; lane < first + shape.PerFragment; lane++)
                        if (lane < shape.Lanes && lanes[lane] != 0) LaneValue(lanes[lane], shape);
                        else Scalar(shape.Lane, 0);
                    il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, Enumerable.Repeat(shape.Lane, shape.PerFragment).ToArray()));
                    return;
                }
                Fragment(vector, fragment);
                for (int lane = first; lane < Math.Min(first + shape.PerFragment, shape.Lanes); lane++)
                {
                    if (lanes[lane] == 0) continue;
                    il.Emit(OpCodes.Ldc_I4, lane - first);
                    LaneValue(lanes[lane], shape);
                    il.Emit(OpCodes.Call, Api(shape.Bits, "WithElement", shape.Lane, V(shape.Lane, shape.Bits), typeof(int), shape.Lane));
                }
            });
            return;
        }
        LocalBuilder copy = Rent(shape.Cil);
        values.Load(vector);
        il.Emit(OpCodes.Stloc, copy);
        il.Emit(OpCodes.Ldloca, copy);
        il.Emit(OpCodes.Conv_U);
        LaneOffset(position, shape);
        LaneValue(element, shape);
        il.Emit(OpCodes.Stobj, shape.Lane);
        il.Emit(OpCodes.Ldloc, copy);
        Release(copy);
    }

    /// <summary>Adds the byte offset of a variable lane index to the address on the stack. An index past the last lane
    /// yields poison in LLVM; it reads lane 0 here instead of memory beyond the vector.</summary>
    private void LaneOffset(nint position, VectorShape shape)
    {
        values.Load(position);
        if (TypeSystem.Width(Llvm.LLVMTypeOf(position)) > 64) il.Emit(OpCodes.Call, typeof(WideInteger).GetMethod(nameof(WideInteger.Low))!);
        il.Emit(OpCodes.Conv_U8);
        LocalBuilder index = Rent(typeof(ulong));
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I8, (long)shape.Lanes);
        il.Emit(OpCodes.Clt_Un);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.And);
        Release(index);
        il.Emit(OpCodes.Ldc_I8, (long)shape.LaneBits / 8);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Add);
    }

    /// <summary>Pushes a scalar as a lane of the shape: pointers as 64-bit integers, i1 as all ones or zero.</summary>
    private void LaneValue(nint element, VectorShape shape)
    {
        LoadLane(element);
        if (shape.Mask)
        {
            il.Emit(OpCodes.Neg);
            if (shape.LaneBits == 64) il.Emit(OpCodes.Conv_I8);
        }
        else if (TypeSystem.Kind(Llvm.LLVMTypeOf(element)) == 12)
            il.Emit(OpCodes.Conv_I8);
    }

    /// <summary>
    /// A shufflevector: each result fragment is classified by the source fragments its lanes come from. Lanes from one
    /// fragment are that fragment (in order) or a Shuffle with constant indices, which RyuJIT compiles to one instruction
    /// where the host has it (pshufd, shufps, pshufb, tbl); lanes from two fragments that are halves of each are Create
    /// of the halves (movlhps, unpckhpd), and any other mix is a blend of such shuffles (Vectors.Select: pblendvb or bsl). An i1 vector is
    /// shuffled as a mask at the result's lane width.
    /// </summary>
    internal void Shuffle(nint value)
    {
        nint first = Llvm.LLVMGetOperand(value, 0), second = Llvm.LLVMGetOperand(value, 1);
        int lanes = Shape(first).Lanes;
        Gather(Shape(value), [first, second], Enumerable.Range(0, Shape(value).Lanes).Select(lane =>
            Llvm.LLVMGetMaskValue(value, (uint)lane) is int element and >= 0 ? element < lanes ? (0, element) : (1, element - lanes) : ((int, int)?)null).ToArray());
    }

    /// <summary>
    /// Builds <paramref name="result"/> from lanes of <paramref name="operands"/>, <paramref name="map"/> naming the
    /// operand and lane of each result lane (null where it is undefined), for shufflevector and llvm.vector.reverse,
    /// insert and extract. Operands of another fragment width are viewed in the result's (<see cref="Part"/>), except
    /// that a Vector256 of 8- or 16-bit lanes from Vector128 operands is gathered as its two halves and joined
    /// (vinserti128): AVX2 has no shuffle of such lanes across the halves of a Vector256 (vpermd and vpermq move 32 and
    /// 64 bits), and SSE's pshufb shuffles a Vector128 whole.
    /// </summary>
    private void Gather(VectorShape result, nint[] operands, (int Operand, int Lane)?[] map)
    {
        VectorShape[] inputs = operands.Select(operand => result.Mask ? types.Shape(Shape(operand).Lanes, result.Lane, mask: true) : Shape(operand)).ToArray();
        // Lanes of a zero vector, as the padding of a shorter vector, are cleared with one and of the other lanes.
        bool[] zero = operands.Select(operand => Llvm.LLVMIsNull(operand) != 0).ToArray();
        bool halves = result.Bits == 256 && result.LaneBits < 32 && Enumerable.Range(0, operands.Length).All(operand => zero[operand] || inputs[operand].Bits == 128);
        void Own(int operand, int fragment)
        {
            if (result.Mask) LoadMask(operands[operand], inputs[operand], fragment);
            else Fragment(operands[operand], fragment);
        }
        void Source(int operand, int fragment, int bits) => Part(inputs[operand], own => Own(operand, own), bits, fragment);
        Build(result, index =>
        {
            if (!halves)
            {
                Gathered(index, result.Bits);
                return;
            }
            Gathered(2 * index, 128);
            Gathered(2 * index + 1, 128);
            il.Emit(OpCodes.Call, Api(256, "Create", result.Lane, V(result.Lane, 128), V(result.Lane, 128)));
        });

        // Pushes fragment index of the result in fragments of bits.
        void Gathered(int index, int bits)
        {
            int per = bits / result.LaneBits;
            // (operand, fragment) -> the lane each result lane takes from it, -1 elsewhere.
            var sources = new Dictionary<(int Operand, int Fragment), int[]>();
            bool[] cleared = new bool[per];
            for (int lane = 0; lane < per; lane++)
            {
                int global = index * per + lane;
                if (global >= result.Lanes || map[global] is not (int operand, int element)) continue;
                if (zero[operand])
                {
                    cleared[lane] = true;
                    continue;
                }
                var key = (operand, element / per);
                if (!sources.TryGetValue(key, out int[]? pattern)) sources.Add(key, pattern = Enumerable.Repeat(-1, per).ToArray());
                pattern[lane] = element % per;
            }
            if (sources.Count == 0)
            {
                Zero(result.Lane, bits);
                return;
            }
            Combine(sources, bits, per);
            if (!cleared.Contains(true)) return;
            // A vector load of fewer bytes than a fragment reads them into its low lanes and zeros above (Vectors.Load), so
            // the lanes past its own that a shuffle keeps in place are zero already: the zero padding of an 8-byte row
            // for psadbw is no instruction, as natively after movq.
            if (!result.Mask && sources.Count == 1 && sources.Single() is { Key: (int only, 0), Value: int[] kept } && inputs[only].Bits == bits &&
                ZeroAbove(operands[only], inputs[only]) &&
                Enumerable.Range(0, per).All(lane => (kept[lane] < 0 || kept[lane] == lane) && (!cleared[lane] || lane >= inputs[only].Lanes)))
                return;
            for (int lane = 0; lane < per; lane++) Scalar(IntegerLane(result.Lane), cleared[lane] ? 0 : -1);
            il.Emit(OpCodes.Call, Api(bits, "Create", null, Enumerable.Repeat(IntegerLane(result.Lane), per).ToArray()));
            As(IntegerLane(result.Lane), result.Lane, bits);
            Call("BitwiseAnd", result.Lane, 2, bits);
        }

        void Combine(Dictionary<(int Operand, int Fragment), int[]> sources, int bits, int per)
        {
            if (sources.Count == 2 && Halves(sources, per) is var (lower, upper))
            {
                if (bits == 256)
                {
                    foreach ((int operand, int fragment, bool high) in new[] { lower, upper }) Source(operand, 2 * fragment + (high ? 1 : 0), 128);
                    il.Emit(OpCodes.Call, Api(256, "Create", result.Lane, Half(result.Lane, 256), Half(result.Lane, 256)));
                }
                else
                {
                    // The halves of a Vector128 as the lanes of a Vector128<double>: unpcklpd and unpckhpd on x64, one ins or
                    // ext on ARM64 (Vectors.Halves, SV-38). Vector64 has no hardware acceleration on x64, where Create of two
                    // goes through memory.
                    SourceElement(lower);
                    SourceElement(upper);
                    il.Emit(OpCodes.Call, Helper(nameof(Vectors.Halves), null, V(typeof(double), 128), typeof(int), V(typeof(double), 128), typeof(int)));
                    As(typeof(double), result.Lane, 128);
                }
                return;
            }
            if (bits == 128 && Unzip(sources, per) is var ((lowOperand, lowFragment), (highOperand, highFragment), odd))
            {
                Source(lowOperand, lowFragment, 128);
                if ((lowOperand, lowFragment) == (highOperand, highFragment))
                {
                    il.Emit(OpCodes.Call, Helper(odd ? nameof(Vectors.OddLanes) : nameof(Vectors.EvenLanes), result.Lane, V(result.Lane, 128)));
                    return;
                }
                Source(highOperand, highFragment, 128);
                il.Emit(OpCodes.Call, Helper(odd ? nameof(Vectors.UnzipOdd) : nameof(Vectors.UnzipEven), result.Lane, V(result.Lane, 128), V(result.Lane, 128)));
                return;
            }
            if (bits == 128 && result.LaneBits <= 16 && sources.Count is >= 2 and <= 4 &&
                sources.Values.All(pattern => pattern.Where((element, lane) => element >= 0 && element != lane).Any()))
            {
                // Lanes of 8 and 16 bits from two to four fragments that each need a shuffle: byte shuffles that zero the
                // lanes the other sources supply, or'ed (Vectors.ShuffleBytes), behind one test of SSSE3, which ILC makes
                // at run time at the baseline instruction set, instead of a shuffle and a blend per source.
                int bytes = result.LaneBits / 8;
                foreach (((int operand, int fragment), int[] pattern) in sources)
                {
                    Source(operand, fragment, 128);
                    As(result.Lane, typeof(byte), 128);
                    for (int index = 0; index < 16; index++) Scalar(typeof(byte), pattern[index / bytes] is >= 0 and int element ? element * bytes + index % bytes : 0x80);
                    il.Emit(OpCodes.Call, Api(128, "Create", null, Enumerable.Repeat(typeof(byte), 16).ToArray()));
                }
                il.Emit(OpCodes.Call, Helper(nameof(Vectors.ShuffleBytes), null, Enumerable.Repeat(V(typeof(byte), 128), 2 * sources.Count).ToArray()));
                As(typeof(byte), result.Lane, 128);
                return;
            }
            bool firstSource = true;
            foreach (((int operand, int fragment), int[] pattern) in sources)
            {
                if (!firstSource)
                {
                    // The lanes this source supplies, from the shuffled source, else the lanes gathered so far.
                    LocalBuilder gathered = Rent(V(result.Lane, bits));
                    il.Emit(OpCodes.Stloc, gathered);
                    for (int lane = 0; lane < per; lane++) Scalar(IntegerLane(result.Lane), pattern[lane] >= 0 ? -1 : 0);
                    il.Emit(OpCodes.Call, Api(bits, "Create", null, Enumerable.Repeat(IntegerLane(result.Lane), per).ToArray()));
                    As(IntegerLane(result.Lane), result.Lane, bits);
                    Permute(operand, fragment, pattern, bits);
                    il.Emit(OpCodes.Ldloc, gathered);
                    il.Emit(OpCodes.Call, Helper(nameof(Vectors.Select), result.Lane, V(result.Lane, bits), V(result.Lane, bits), V(result.Lane, bits)));
                    Release(gathered);
                }
                else
                    Permute(operand, fragment, pattern, bits);
                firstSource = false;
            }
        }

        void SourceElement((int Operand, int Fragment, bool Upper) half)
        {
            Source(half.Operand, half.Fragment, 128);
            As(result.Lane, typeof(double), 128);
            il.Emit(half.Upper ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        }

        void Permute(int operand, int fragment, int[] pattern, int bits)
        {
            Source(operand, fragment, bits);
            if (pattern.Select((element, lane) => element < 0 || element == lane).All(identity => identity)) return;
            // Unused lanes repeat a used index, which keeps a broadcast a broadcast.
            int fill = pattern.First(element => element >= 0);
            int[] chosen = [.. Enumerable.Range(0, pattern.Length).Select(lane => pattern[lane] >= 0 ? pattern[lane] : pattern.All(element => element < 0 || element == fill) ? fill : lane)];
            int form = bits == 128 ? PermuteForm(pattern, result.LaneBits / 8) : 0;
            if (bits == 128 && result.LaneBits <= 16)
            {
                // Lanes of 8 and 16 bits by byte indices, through pshufb where the host has SSSE3 (Vectors.ShuffleBytes, SV-40),
                // which ILC tests at run time at the baseline instruction set, where Vector128.Shuffle of them is software;
                // one permute instruction on ARM64 where the indices are one (SV-38).
                int bytes = result.LaneBits / 8;
                As(result.Lane, typeof(byte), 128);
                for (int index = 0; index < 16; index++) Scalar(typeof(byte), chosen[index / bytes] * bytes + index % bytes);
                il.Emit(OpCodes.Call, Api(128, "Create", null, Enumerable.Repeat(typeof(byte), 16).ToArray()));
                if (form != 0)
                {
                    il.Emit(OpCodes.Ldc_I4, form);
                    il.Emit(OpCodes.Ldc_I4, bytes);
                    il.Emit(OpCodes.Call, Helper(nameof(Vectors.ShuffleBytes), null, V(typeof(byte), 128), V(typeof(byte), 128), typeof(int), typeof(int)));
                }
                else
                    il.Emit(OpCodes.Call, Helper(nameof(Vectors.ShuffleBytes), null, V(typeof(byte), 128), V(typeof(byte), 128)));
                As(typeof(byte), result.Lane, 128);
                return;
            }
            Type indices = IntegerLane(result.Lane);
            for (int lane = 0; lane < pattern.Length; lane++) Scalar(indices, chosen[lane]);
            il.Emit(OpCodes.Call, Api(bits, "Create", null, Enumerable.Repeat(indices, pattern.Length).ToArray()));
            if (form != 0)
            {
                // One permute instruction on ARM64 where the indices are one, the constant Shuffle elsewhere (SV-38).
                As(indices, result.Lane, 128);
                il.Emit(OpCodes.Ldc_I4, form);
                il.Emit(OpCodes.Call, Helper(nameof(Vectors.Shuffle), result.Lane, V(result.Lane, 128), V(result.Lane, 128), typeof(int)));
                return;
            }
            il.Emit(OpCodes.Call, Api(bits, "Shuffle", null, V(result.Lane, bits), V(indices, bits)));
        }

        // A de-interleave by two (SV-40): the result's lower half from every other lane of one source fragment, its upper
        // half from every other lane of another (or of the same), all even or all odd lanes. Returns the two sources and
        // whether the lanes are odd.
        static ((int, int) Lower, (int, int) Upper, bool Odd)? Unzip(Dictionary<(int Operand, int Fragment), int[]> sources, int per)
        {
            if (per < 4 || sources.Count > 2) return null;
            int half = per / 2, parity = -1;
            (int, int)? lower = null, upper = null;
            foreach (((int, int) source, int[] pattern) in sources)
            {
                bool inLower = false, inUpper = false;
                for (int lane = 0; lane < per; lane++)
                {
                    if (pattern[lane] < 0) continue;
                    int offset = pattern[lane] - 2 * (lane % half);
                    if (offset is not (0 or 1) || parity >= 0 && offset != parity) return null;
                    parity = offset;
                    inLower |= lane < half;
                    inUpper |= lane >= half;
                }
                if (inLower && lower is not null || inUpper && upper is not null) return null;
                if (inLower) lower = source;
                if (inUpper) upper = source;
            }
            if (parity < 0) return null;
            return (lower ?? upper!.Value, upper ?? lower!.Value, parity == 1);
        }

        // Two sources, one filling the result's lower half and the other its upper half, each with one of its own
        // halves lane for lane.
        static ((int, int, bool), (int, int, bool))? Halves(Dictionary<(int Operand, int Fragment), int[]> sources, int per)
        {
            if (per < 2) return null;
            int half = per / 2;
            (int, int, bool)? lower = null, upper = null;
            foreach (((int operand, int fragment), int[] pattern) in sources)
            {
                bool inLower = pattern.Take(half).Any(element => element >= 0), inUpper = pattern.Skip(half).Any(element => element >= 0);
                if (inLower == inUpper) return null;
                int offset = inLower ? 0 : half;
                int? start = null;
                for (int lane = 0; lane < half; lane++)
                {
                    int element = pattern[offset + lane];
                    if (element < 0) continue;
                    if (start is null) start = element - lane;
                    else if (element - lane != start) return null;
                }
                if (start != 0 && start != half) return null;
                if (inLower) lower = (operand, fragment, start == half);
                else upper = (operand, fragment, start == half);
            }
            return lower is { } low && upper is { } high ? (low, high) : null;
        }
    }

    /// <summary>
    /// The AdvSimd permute (<see cref="Vectors.Shuffle{T}"/>'s form) that gives a shuffle of one fragment, pattern[i] the
    /// source lane of result lane i or -1 where it is free, or 0 for none (SV-38): zip1, zip2, uzp1, uzp2, trn1 or trn2 of
    /// the fragment with itself, a rotation (ext) or the reversal of lanes within 16-, 32- or 64-bit groups (rev16, rev32,
    /// rev64). A broadcast is left to RyuJIT, which makes it a dup.
    /// </summary>
    private static int PermuteForm(int[] pattern, int laneBytes)
    {
        int per = pattern.Length;
        if (per < 2 || pattern.Where(element => element >= 0).Distinct().Count() <= 1) return 0;
        bool Matches(Func<int, int> lane) => Enumerable.Range(0, per).All(index => pattern[index] < 0 || pattern[index] == lane(index) % per);
        if (Matches(index => index / 2)) return Vectors.PermuteZip1;
        if (Matches(index => per / 2 + index / 2)) return Vectors.PermuteZip2;
        if (Matches(index => 2 * index)) return Vectors.PermuteUnzip1;
        if (Matches(index => 2 * index + 1)) return Vectors.PermuteUnzip2;
        if (Matches(index => index & ~1)) return Vectors.PermuteTranspose1;
        if (Matches(index => index | 1)) return Vectors.PermuteTranspose2;
        for (int count = 1; count < per; count++)
            if (Matches(index => index + count)) return Vectors.PermuteRotate | count << 5;
        for (int group = 2; group * laneBytes <= 8; group *= 2)
            if (Matches(index => index / group * group + group - 1 - index % group)) return Vectors.PermuteReverse | group * laneBytes << 5;
        return 0;
    }

    // ---- Reductions ----

    /// <summary>
    /// llvm.vector.reduce.*, which the backend lowers itself (expand-reductions runs only on the functions the
    /// scalarizer takes): lanes of a power-of-two vector combine pairwise as expand-reductions and LLVM's backends do,
    /// an integer sum through Vector128.Sum, other vectors lane by lane; fadd and fmul are ordered from the start value
    /// unless they may reassociate; an i1 vector is reduced as its bits.
    /// </summary>
    private void Reduce(nint instruction, string kind)
    {
        bool ordered = kind is "fadd" or "fmul";
        nint vector = Llvm.LLVMGetOperand(instruction, ordered ? 1u : 0u);
        nint type = Llvm.LLVMTypeOf(instruction);
        VectorShape shape = Shape(vector);
        if (shape.Mask)
        {
            MaskBits(shape, index => Fragment(vector, index));
            // i1 lanes: add and xor are parity, mul, and, smax and umin are "all", or, umax and smin are "any".
            if (kind is "add" or "xor")
                il.Emit(OpCodes.Call, typeof(System.Numerics.BitOperations).GetMethod(nameof(System.Numerics.BitOperations.PopCount), [typeof(ulong)])!);
            else if (kind is "mul" or "and" or "smax" or "umin")
            {
                il.Emit(OpCodes.Ldc_I8, shape.Lanes == 64 ? -1L : (1L << shape.Lanes) - 1);
                il.Emit(OpCodes.Ceq);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Conv_U8);
                il.Emit(OpCodes.Cgt_Un);
            }
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.And);
            return;
        }
        if (ordered)
        {
            ReduceFloating(instruction, kind, vector, shape);
            return;
        }
        bool floating = shape.Lane == typeof(float) || shape.Lane == typeof(double);
        Type lane = !floating && (kind is "umax" or "umin" || shape.LaneBits < 32 && kind is not ("smax" or "smin")) ? Unsigned(shape.Lane) : shape.Lane;
        string operation = kind switch
        {
            "add" => "Add",
            "mul" => "Multiply",
            "and" => "BitwiseAnd",
            "or" => "BitwiseOr",
            "xor" => "Xor",
            "smax" or "umax" or "fmaximum" => "Max",
            "smin" or "umin" or "fminimum" => "Min",
            "fmax" => "MaxNumber",
            _ => "MinNumber"
        };
        if (kind == "add" && shape.Lanes == shape.PerFragment * shape.Fragments && System.Numerics.BitOperations.IsPow2(shape.Fragments))
        {
            Fold(vector, shape, lane, operation);
            il.Emit(OpCodes.Call, Api(shape.Bits, "Sum", lane, V(lane, shape.Bits)));
        }
        else if (System.Numerics.BitOperations.IsPow2(shape.Lanes))
            ReduceTree(vector, shape, lane, operation);
        else
        {
            MethodInfo? combine = floating ? shape.Lane.GetMethod(operation, [shape.Lane, shape.Lane]) : null;
            for (int element = 0; element < shape.Lanes; element++)
            {
                Fragment(vector, element / shape.PerFragment);
                As(shape.Lane, lane, shape.Bits);
                il.Emit(OpCodes.Ldc_I4, element % shape.PerFragment);
                il.Emit(OpCodes.Call, Api(shape.Bits, "GetElement", lane, V(lane, shape.Bits), typeof(int)));
                if (element == 0) continue;
                if (combine is not null) il.Emit(OpCodes.Call, combine);
                else
                    switch (kind)
                    {
                        case "add": il.Emit(OpCodes.Add); break;
                        case "mul": il.Emit(OpCodes.Mul); break;
                        case "and": il.Emit(OpCodes.And); break;
                        case "or": il.Emit(OpCodes.Or); break;
                        case "xor": il.Emit(OpCodes.Xor); break;
                        default:
                            // Narrow lanes are extended by GetElement as their view says, so int comparisons order them.
                            Type compared = shape.LaneBits < 32 ? typeof(int) : lane;
                            il.Emit(OpCodes.Call, typeof(Math).GetMethod(operation, [compared, compared])!);
                            break;
                    }
            }
        }
        if (!floating) values.Normalize(type);
    }

    /// <summary>Pushes the fragments of a vector combined lane by lane, fragment j with fragment j + count / 2 while there
    /// are several, as LLVM halves a vector; the fragment count is a power of two.</summary>
    private void Fold(nint vector, VectorShape shape, Type lane, string operation)
    {
        void Pair(int count, int index)
        {
            if (count == shape.Fragments)
            {
                Fragment(vector, index);
                As(shape.Lane, lane, shape.Bits);
                return;
            }
            Pair(count * 2, index);
            Pair(count * 2, index + count);
            Call(operation, lane, 2, shape.Bits);
        }
        Pair(1, 0);
    }

    /// <summary>Pushes lane 0 of a power-of-two vector after combining its upper half with its lower half until one lane
    /// is left: the fragments first, then the lanes of the last one by shuffles. A 256-bit fragment first combines its
    /// 128-bit halves, which is the same step and avoids shuffling a Vector256, which .NET does lane by lane where the
    /// host has no AVX.</summary>
    private void ReduceTree(nint vector, VectorShape shape, Type lane, string operation)
    {
        Fold(vector, shape, lane, operation);
        int lanes = Math.Min(shape.Lanes, shape.PerFragment), per = shape.PerFragment;
        if (shape.Bits == 256)
        {
            LocalBuilder whole = Rent(V(lane, 256));
            il.Emit(OpCodes.Stloc, whole);
            il.Emit(OpCodes.Ldloc, whole);
            il.Emit(OpCodes.Call, Api(256, "GetLower", lane, V(lane, 256)));
            if (lanes == per)
            {
                il.Emit(OpCodes.Ldloc, whole);
                il.Emit(OpCodes.Call, Api(256, "GetUpper", lane, V(lane, 256)));
                il.Emit(OpCodes.Call, Api(128, operation, lane, V(lane, 128), V(lane, 128)));
                lanes /= 2;
            }
            Release(whole);
            per /= 2;
        }
        Type owner = typeof(Vector128);
        Type Fragment(Type type) => V(type, 128);
        Type fragment = Fragment(lane), indices = IntegerLane(lane);
        LocalBuilder folded = Rent(fragment);
        il.Emit(OpCodes.Stloc, folded);
        for (int width = lanes / 2; width >= 1; width /= 2)
        {
            il.Emit(OpCodes.Ldloc, folded);
            il.Emit(OpCodes.Ldloc, folded);
            for (int element = 0; element < per; element++) Scalar(indices, element < width ? element + width : element);
            il.Emit(OpCodes.Call, Lookup(owner, "Create", null, Enumerable.Repeat(indices, per).ToArray()));
            // The upper lanes to the lower ones: an ext on ARM64, where the other lanes are free (SV-38).
            Reinterpret(Fragment(indices), fragment);
            il.Emit(OpCodes.Ldc_I4, Vectors.PermuteRotate | width << 5);
            il.Emit(OpCodes.Call, Lookup(typeof(Vectors), nameof(Vectors.Shuffle), lane, [fragment, fragment, typeof(int)]));
            il.Emit(OpCodes.Call, Lookup(owner, operation, lane, [fragment, fragment]));
            il.Emit(OpCodes.Stloc, folded);
        }
        il.Emit(OpCodes.Ldloc, folded);
        il.Emit(OpCodes.Call, Lookup(owner, "ToScalar", lane, [fragment]));
        Release(folded);
    }

    private void ReduceFloating(nint instruction, string kind, nint vector, VectorShape shape)
    {
        OpCode operation = kind == "fadd" ? OpCodes.Add : OpCodes.Mul;
        OpCode round = shape.Lane == typeof(float) ? OpCodes.Conv_R4 : OpCodes.Conv_R8;
        values.Load(Llvm.LLVMGetOperand(instruction, 0));
        if ((Llvm.LLVMGetFastMathFlags(instruction) & 1) != 0 && System.Numerics.BitOperations.IsPow2(shape.Lanes))
        {
            ReduceTree(vector, shape, shape.Lane, kind == "fadd" ? "Add" : "Multiply");
            il.Emit(operation);
            il.Emit(round);
            return;
        }
        for (int element = 0; element < shape.Lanes; element++)
        {
            Fragment(vector, element / shape.PerFragment);
            il.Emit(OpCodes.Ldc_I4, element % shape.PerFragment);
            il.Emit(OpCodes.Call, Api(shape.Bits, "GetElement", shape.Lane, V(shape.Lane, shape.Bits), typeof(int)));
            il.Emit(operation);
            il.Emit(round);
        }
    }

    // ---- Intrinsics ----

    /// <summary>
    /// llvm.fshl and llvm.fshr: with one count for every lane, s = count mod width and fshl = high &lt;&lt; s | (low
    /// &gt;&gt;&gt; 1) &gt;&gt;&gt; (width - 1 - s), which never shifts by the whole width, and fshr its mirror; a
    /// count per lane goes lane by lane.
    /// </summary>
    private void FunnelShift(VectorShape shape, nint high, nint low, nint count, bool right)
    {
        Type lane = Unsigned(shape.Lane);
        if (SplatScalar(count) is not nint scalar)
        {
            MethodInfo helper = Helper(nameof(Vectors.FunnelShift), lane, V(lane, shape.Bits), V(lane, shape.Bits), V(lane, shape.Bits), typeof(bool));
            Build(shape, index =>
            {
                foreach (nint operand in new[] { high, low, count })
                {
                    Fragment(operand, index);
                    As(shape.Lane, lane, shape.Bits);
                }
                il.Emit(right ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, helper);
                As(lane, shape.Lane, shape.Bits);
            });
            return;
        }
        int? constant = ConstantCount(scalar) & (shape.LaneBits - 1);
        LocalBuilder? amount = null;
        if (constant is null)
        {
            amount = Rent(typeof(int));
            LoadLaneScalar(scalar);
            if (shape.LaneBits == 64) il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4, shape.LaneBits - 1);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, amount);
        }
        MethodInfo near = Api(shape.Bits, right ? "ShiftRightLogical" : "ShiftLeft", null, V(lane, shape.Bits), typeof(int));
        MethodInfo far = Api(shape.Bits, right ? "ShiftLeft" : "ShiftRightLogical", null, V(lane, shape.Bits), typeof(int));
        Build(shape, index =>
        {
            Fragment(right ? low : high, index);
            As(shape.Lane, lane, shape.Bits);
            if (amount is null) il.Emit(OpCodes.Ldc_I4, constant!.Value);
            else il.Emit(OpCodes.Ldloc, amount);
            il.Emit(OpCodes.Call, near);
            Fragment(right ? high : low, index);
            As(shape.Lane, lane, shape.Bits);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, far);
            if (amount is null) il.Emit(OpCodes.Ldc_I4, shape.LaneBits - 1 - constant!.Value);
            else
            {
                il.Emit(OpCodes.Ldc_I4, shape.LaneBits - 1);
                il.Emit(OpCodes.Ldloc, amount);
                il.Emit(OpCodes.Sub);
            }
            il.Emit(OpCodes.Call, far);
            Call("BitwiseOr", lane, 2, shape.Bits);
            As(lane, shape.Lane, shape.Bits);
        });
        if (amount is not null) Release(amount);
    }

    /// <summary>Translates a generic vector intrinsic (<see cref="Intrinsics"/>); false for any other call.</summary>
    internal bool Intrinsic(nint instruction, string name)
    {
        nint type = Llvm.LLVMTypeOf(instruction);
        if (name.StartsWith("llvm.vector.reduce.", StringComparison.Ordinal) && Intrinsics(name, type))
        {
            Reduce(instruction, name.Split('.')[3]);
            return true;
        }
        if (types.Vector(type) is not VectorShape shape || !Intrinsics(name, type)) return false;
        string operation = name.Split('.')[1];
        nint Operand(uint index) => Llvm.LLVMGetOperand(instruction, index);
        if (operation == "vector")
        {
            // reverse, extract (a subvector at a constant lane) and insert (one at a constant lane).
            nint vector = Operand(0);
            int count = Shape(vector).Lanes;
            string kind = name.Split('.')[2];
            long position = kind == "reverse" ? 0 : Llvm.LLVMConstIntGetSExtValue(Operand(kind == "insert" ? 2u : 1u));
            int inserted = kind == "insert" ? Shape(Operand(1)).Lanes : 0;
            Gather(shape, kind == "insert" ? [vector, Operand(1)] : [vector], Enumerable.Range(0, shape.Lanes).Select(lane => kind switch
            {
                "reverse" => (0, count - 1 - lane),
                "extract" => (0, (int)position + lane),
                _ => lane >= position && lane < position + inserted ? (1, lane - (int)position) : ((int, int)?)(0, lane)
            }).ToArray());
            return true;
        }
        if (operation is "fptosi" or "fptoui")
        {
            FloatToInteger(Operand(0), Shape(Operand(0)), shape, signed: operation == "fptosi", saturate: true);
            return true;
        }
        if (operation is "ctpop" or "ctlz" or "cttz" or "bswap" or "bitreverse")
        {
            Type lane = Unsigned(shape.Lane);
            MethodInfo helper = typeof(Vectors).GetMethod(operation switch
            {
                "ctpop" => nameof(Vectors.PopCount),
                "ctlz" => nameof(Vectors.LeadingZeroCount),
                "cttz" => nameof(Vectors.TrailingZeroCount),
                "bswap" => nameof(Vectors.ByteSwap),
                _ => nameof(Vectors.ReverseBits)
            }, [V(lane, shape.Bits)])!;
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                As(shape.Lane, lane, shape.Bits);
                il.Emit(OpCodes.Call, helper);
                As(lane, shape.Lane, shape.Bits);
            });
            return true;
        }
        if (operation is "fshl" or "fshr")
        {
            FunnelShift(shape, Operand(0), Operand(1), Operand(2), operation == "fshr");
            return true;
        }
        if (shape.Mask && operation is "abs" or "sadd" or "uadd" or "ssub" or "usub")
        {
            // A mask's lanes are all ones (true, -1 as a one-bit integer) or zero, which Abs, AddSaturate and
            // SubtractSaturate of the wider lanes would break (review 1.45): one-bit abs is the identity, a saturating
            // sum is or, a saturating difference and-not.
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                if (operation == "abs") return;
                Fragment(Operand(1), index);
                Call(operation.EndsWith("add", StringComparison.Ordinal) ? "BitwiseOr" : "AndNot", shape.Lane, 2, shape.Bits);
            });
            return true;
        }
        if (operation is "smin" or "smax" or "umin" or "umax")
        {
            Type lane = operation[0] == 'u' ? Unsigned(shape.Lane) : shape.Lane;
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                As(shape.Lane, lane, shape.Bits);
                Fragment(Operand(1), index);
                As(shape.Lane, lane, shape.Bits);
                Call(operation.EndsWith("min", StringComparison.Ordinal) ? "Min" : "Max", lane, 2, shape.Bits);
                As(lane, shape.Lane, shape.Bits);
            });
            return true;
        }
        if (operation is "sadd" or "uadd" or "ssub" or "usub")
        {
            Type lane = operation[0] == 'u' ? Unsigned(shape.Lane) : shape.Lane;
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                As(shape.Lane, lane, shape.Bits);
                Fragment(Operand(1), index);
                As(shape.Lane, lane, shape.Bits);
                Call(operation.EndsWith("add", StringComparison.Ordinal) ? "AddSaturate" : "SubtractSaturate", lane, 2, shape.Bits);
                As(lane, shape.Lane, shape.Bits);
            });
            return true;
        }
        if (operation == "fmuladd")
        {
            // May round twice, as the scalar lowering does (architecture.md): the product, then the sum.
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                Fragment(Operand(1), index);
                Call("Multiply", shape.Lane, 2, shape.Bits);
                Fragment(Operand(2), index);
                Call("Add", shape.Lane, 2, shape.Bits);
            });
            return true;
        }
        if (operation == "copysign")
        {
            // The sign bit of the second operand and the other bits of the first; Vector128.CopySign is a call in a
            // method too large for RyuJIT to inline (see Operators).
            Build(shape, index =>
            {
                if (shape.Lane == typeof(float)) il.Emit(OpCodes.Ldc_R4, -0.0f);
                else il.Emit(OpCodes.Ldc_R8, -0.0);
                il.Emit(OpCodes.Call, Api(shape.Bits, "Create", null, shape.Lane));
                Fragment(Operand(1), index);
                Fragment(Operand(0), index);
                Call("ConditionalSelect", shape.Lane, 3, shape.Bits);
            });
            return true;
        }
        if (operation == "round")
        {
            Build(shape, index =>
            {
                Fragment(Operand(0), index);
                il.Emit(OpCodes.Ldc_I4, (int)MidpointRounding.AwayFromZero);
                il.Emit(OpCodes.Call, Api(shape.Bits, "Round", null, V(shape.Lane, shape.Bits), typeof(MidpointRounding)));
            });
            return true;
        }
        (string method, int arity, bool generic) = operation switch
        {
            "abs" => ("Abs", 1, true),
            "fabs" => ("Abs", 1, true),
            "sqrt" => ("Sqrt", 1, true),
            "fma" => ("FusedMultiplyAdd", 3, false),
            "minnum" => ("MinNumber", 2, true),
            "maxnum" => ("MaxNumber", 2, true),
            "minimum" => ("Min", 2, true),
            "maximum" => ("Max", 2, true),
            "floor" => ("Floor", 1, false),
            "ceil" => ("Ceiling", 1, false),
            "trunc" => ("Truncate", 1, false),
            _ => ("Round", 1, false)
        };
        Build(shape, index =>
        {
            for (uint operand = 0; operand < arity; operand++) Fragment(Operand(operand), index);
            il.Emit(OpCodes.Call, Api(shape.Bits, method, generic ? shape.Lane : null, Enumerable.Repeat(V(shape.Lane, shape.Bits), arity).ToArray()));
        });
        return true;
    }
}
