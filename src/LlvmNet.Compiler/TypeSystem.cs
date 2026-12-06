using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Intrinsics;
using LlvmNet.Runtime;

namespace LlvmNet;

/// <summary>
/// How a fixed-length vector of 8- to 64-bit integers, pointers, float, double or i1 is held in CIL by the typed
/// vector lowering (ADR-16 Level 1): as fragments of <see cref="Vector128{T}"/>, or with --vector-width=256 of
/// <see cref="Vector256{T}"/> for a vector of more than 128 bits (a shorter one stays a Vector128, SV-41), one value
/// when the vector fits one fragment (the unused upper lanes of a shorter one are undefined) and otherwise a struct
/// with one field per fragment. Integer lanes are signed and pointers are 64-bit integers; operations reinterpret them
/// where they need another view. An i1 vector is a mask: each lane all ones or zero, as wide as its lane count gives
/// (the module's widest fragment bits over the lane count rounded up to a power of two, from 8 to 64 bits), whatever
/// comparison produced it. <see cref="Bits"/> is the width of the vector's own fragments.
/// </summary>
internal sealed record VectorShape(int Lanes, Type Lane, int LaneBits, bool Mask, Type Fragment, Type Cil, FieldInfo[] Fields, int Bits)
{
    internal int PerFragment => Bits / LaneBits;
    internal int Fragments => Math.Max(1, Fields.Length);
}

internal sealed class TypeSystem : IDisposable
{
    private readonly nint layout;
    private readonly ModuleBuilder module;
    private readonly bool typedVectors;
    private readonly Dictionary<nint, Type> types = [];
    private readonly Dictionary<nint, VectorShape?> vectors = [];
    private readonly Dictionary<nint, Type> returns = [];
    private readonly Dictionary<(Type Lane, int Fragments, int Bits), (Type Cil, FieldInfo[] Fields)> containers = [];
    private readonly Dictionary<int, Type> blocks = [];

    internal TypeSystem(nint llvmModule, ModuleBuilder module, bool typedVectors, int vectorBits = 128)
    {
        this.module = module;
        this.typedVectors = typedVectors;
        FragmentBits = vectorBits;
        layout = Llvm.LLVMCreateTargetData(Llvm.LLVMGetDataLayoutStr(llvmModule));
        if (Llvm.LLVMPointerSize(layout) != 8 || Llvm.LLVMByteOrder(layout) != 1 || !BitConverter.IsLittleEndian || IntPtr.Size != 8)
            throw new NotSupportedException("Only little-endian 64-bit LLVM modules and .NET hosts are supported.");
    }

    /// <summary>The bits of the widest vector fragment: 128, or 256 with --vector-width=256, where a vector of at most
    /// 128 bits still has a 128-bit fragment (<see cref="Shape"/>).</summary>
    internal int FragmentBits { get; }
    internal long Size(nint type) => checked((long)Llvm.LLVMABISizeOfType(layout, type));
    /// <summary>The bytes a load or store of the type touches, which for a vector of three lanes is less than its size.</summary>
    internal long StoreSize(nint type) => checked((long)Llvm.LLVMStoreSizeOfType(layout, type));
    internal int Alignment(nint type) => checked((int)Llvm.LLVMABIAlignmentOfType(layout, type));
    internal long Offset(nint type, uint index) => checked((long)Llvm.LLVMOffsetOfElement(layout, type, index));
    internal static int Kind(nint type) => Llvm.LLVMGetTypeKind(type);
    internal static int Width(nint type) => Kind(type) == 8 ? checked((int)Llvm.LLVMGetIntTypeWidth(type)) : 0;
    internal static bool IsAggregate(nint type) => Kind(type) is 10 or 11 or 13;

    internal Type Map(nint type)
    {
        if (types.TryGetValue(type, out Type? result))
            return result;
        result = Kind(type) switch
        {
            0 => typeof(void),
            2 => typeof(float),
            3 => typeof(double),
            4 => typeof(Float80),
            8 when Width(type) <= 32 => typeof(int),
            8 when Width(type) <= 64 => typeof(long),
            8 when Width(type) <= 128 => typeof(UInt128),
            12 => typeof(nint),
            13 when Vector(type) is VectorShape shape => shape.Cil,
            10 or 11 or 13 => Aggregate(type),
            _ => throw new NotSupportedException($"Unsupported LLVM type: {Llvm.PrintType(type)}")
        };
        types[type] = result;
        return result;
    }

    /// <summary>
    /// The CIL type a function returns a value of this LLVM type as. A typed vector of at most 16 bytes returns as its
    /// explicit-layout bytes, as before the typed lowering: .NET returns those in registers (RAX and RDX on x64), but a
    /// Vector128 through a hidden buffer, which NativeAOT does not pass on in a tail call through a function pointer,
    /// so a musttail chain of such calls would grow the stack. Wider vectors return through a buffer either way.
    /// </summary>
    internal Type Return(nint type)
    {
        if (Vector(type) is null || Size(type) > 16) return Map(type);
        if (!returns.TryGetValue(type, out Type? result)) returns[type] = result = Aggregate(type, $"__Return{returns.Count}");
        return result;
    }

    /// <summary>Whether <see cref="Return"/> differs from the value's own type, so a return converts it.</summary>
    internal bool ReturnsBytes(nint type) => Vector(type) is not null && Size(type) <= 16;

    internal unsafe Type[] Parameters(nint functionType)
    {
        nint[] parameters = new nint[Llvm.LLVMCountParamTypes(functionType)];
        fixed (nint* pointer = parameters)
            Llvm.LLVMGetParamTypes(functionType, pointer);
        Type[] result = parameters.Select(Map).ToArray();
        return Llvm.LLVMIsFunctionVarArg(functionType) != 0 ? [.. result, typeof(nint)] : result;
    }

    /// <summary>The typed representation of a vector type, or null when the lowering is off or no CIL vector has its lanes.
    /// A mask of more than 64 lanes has none (masks are bits in one ulong): the functions with one are scalarized
    /// (VectorEmitter.Legalize), whose remaining vectors of it, such as the insertelement chain of a bitcast to i80, are
    /// then aggregates as without the lowering, not typed masks that would lose their lanes past 64.</summary>
    internal VectorShape? Vector(nint type)
    {
        if (!typedVectors || Kind(type) != 13) return null;
        if (vectors.TryGetValue(type, out VectorShape? shape)) return shape;
        nint element = Llvm.LLVMGetElementType(type);
        int lanes = checked((int)Llvm.LLVMGetVectorSize(type));
        Type? lane = Kind(element) switch
        {
            2 => typeof(float),
            3 => typeof(double),
            12 => typeof(long),
            8 => Width(element) switch { 1 => lanes <= 64 ? MaskLane(lanes, FragmentBits) : null, 8 => typeof(sbyte), 16 => typeof(short), 32 => typeof(int), 64 => typeof(long), _ => null },
            _ => null
        };
        shape = lane is null ? null : Shape(lanes, lane, Kind(element) == 8 && Width(element) == 1);
        vectors[type] = shape;
        return shape;
    }

    /// <summary>
    /// The shape of <paramref name="lanes"/> lanes of <paramref name="lane"/>, for values of no LLVM type of their own.
    /// With 256-bit fragments, a vector of at most 128 bits (the SLP vectorizer's &lt;4 x i32&gt; and &lt;8 x i8&gt;)
    /// is one Vector128, so that its operations do not compute upper halves it never uses (SV-41); the lowering converts
    /// where values of the two widths meet.
    /// </summary>
    internal VectorShape Shape(int lanes, Type lane, bool mask)
    {
        int bits = LaneBits(lane);
        int width = FragmentBits == 256 && lanes * bits > 128 ? 256 : 128;
        int fragments = (lanes * bits + width - 1) / width;
        Type fragment = (width == 256 ? typeof(Vector256<>) : typeof(Vector128<>)).MakeGenericType(lane);
        if (fragments == 1)
            return new VectorShape(lanes, lane, bits, mask, fragment, fragment, [], width);
        if (!containers.TryGetValue((lane, fragments, width), out var container))
        {
            TypeBuilder builder = module.DefineType(width == 256 ? $"__Vector256x{fragments}x{lane.Name}" : $"__Vector{fragments}x{lane.Name}",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout, typeof(ValueType));
            FieldInfo[] fields = Enumerable.Range(0, fragments).Select(index => (FieldInfo)builder.DefineField($"F{index}", fragment, FieldAttributes.Public)).ToArray();
            containers[(lane, fragments, width)] = container = (builder.CreateType()!, fields);
        }
        return new VectorShape(lanes, lane, bits, mask, fragment, container.Cil, container.Fields, width);
    }

    /// <summary>The lane of a mask of this many lanes: as wide as a fragment's bits shared among them, from 8 to 64 bits.</summary>
    internal static Type MaskLane(int lanes, int fragmentBits) => Math.Clamp(fragmentBits / (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)lanes), 8, 64) switch
    {
        8 => typeof(sbyte),
        16 => typeof(short),
        32 => typeof(int),
        _ => typeof(long)
    };

    internal static int LaneBits(Type lane) => System.Runtime.InteropServices.Marshal.SizeOf(lane) * 8;

    internal (nint Type, long Offset) Element(nint type, uint index)
    {
        if (Kind(type) == 10)
            return (Llvm.LLVMStructGetTypeAtIndex(type, index), Offset(type, index));
        nint element = Llvm.LLVMGetElementType(type);
        return (element, checked(Size(element) * index));
    }

    internal uint ElementCount(nint type) => Kind(type) switch
    {
        10 => Llvm.LLVMCountStructElementTypes(type),
        11 => checked((uint)Llvm.LLVMGetArrayLength2(type)),
        13 => Llvm.LLVMGetVectorSize(type),
        _ => throw new NotSupportedException($"Not an aggregate: {Llvm.PrintType(type)}")
    };

    private Type Aggregate(nint type, string? name = null)
    {
        TypeBuilder aggregate = module.DefineType(name ?? $"__Layout{types.Count}",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.ExplicitLayout,
            typeof(ValueType), PackingSize.Size1, checked((int)Math.Max(Size(type), 1)));
        aggregate.DefineField("Data", typeof(byte), FieldAttributes.Public).SetOffset(0);
        return aggregate.CreateType()!;
    }

    /// <summary>A value type of <paramref name="size"/> bytes, rounded up to 16, for a block of memory in a method's frame:
    /// a local whose address the method takes (PF-24). Its 8-byte field gives it the 8-byte alignment that frame slots
    /// count on (FunctionEmitter.SlotAddress), which RyuJIT gives every local of 8 bytes or more on 64-bit targets anyway,
    /// but ECMA-335 promises only a type's own alignment (BE-49).</summary>
    internal Type Block(int size)
    {
        size = checked((size + 15) & -16);
        if (!blocks.TryGetValue(size, out Type? block))
        {
            TypeBuilder builder = module.DefineType($"__Block{size}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.ExplicitLayout,
                typeof(ValueType), PackingSize.Size8, size);
            builder.DefineField("Data", typeof(long), FieldAttributes.Public).SetOffset(0);
            blocks[size] = block = builder.CreateType()!;
        }
        return block;
    }

    public void Dispose() => Llvm.LLVMDisposeTargetData(layout);
}
