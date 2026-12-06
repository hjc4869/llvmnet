using System.Reflection.Emit;
using LlvmNet.Runtime;

namespace LlvmNet;

/// <summary>
/// Builds the software va_list area of a variadic call: x86-64's register save area (six 8-byte general slots, then
/// eight 16-byte floating-point slots) and overflow area, preceded by the __va_list_tag the callee's va_start copies.
/// Clang lowers the callee's va_arg to the x86-64 rules, so arguments are placed as the System V ABI classifies them:
/// integers and pointers in general slots, float, double and vectors of up to 16 bytes in floating-point slots (one
/// slot each, a 16-byte vector's whole XMM register), long double, larger vectors and aggregates passed by value in
/// memory in the overflow area, and a small aggregate, which Clang passes as its eightbytes (`{ i64, double }`), in one
/// slot per eightbyte when all of them fit, otherwise in the overflow area. va_arg rounds the overflow area's pointer up
/// to an argument's alignment when that is over 8 bytes, so the area starts at an address aligned to the largest
/// alignment of the function's overflow arguments.
/// </summary>
internal sealed class VarArgEmitter(CilCompiler compiler, ILGenerator il, FunctionEmitter emitter)
{
    private LocalBuilder? storage;
    private LocalBuilder? slot;
    /// <summary>The alignment of the area's start, at least 16: the largest one of an argument in its overflow area.</summary>
    private int alignment = 16;
    private static readonly uint byvalKind = Llvm.LLVMGetEnumAttributeKindForName("byval", 5);
    private static readonly uint alignKind = Llvm.LLVMGetEnumAttributeKindForName("align", 5);

    /// <summary>The aggregate type a byval argument points to, or 0 for any other argument.</summary>
    private static nint ByValueType(nint instruction, uint index)
    {
        nint attribute = Llvm.LLVMGetCallSiteEnumAttribute(instruction, index + 1, byvalKind);
        return attribute == 0 ? 0 : Llvm.LLVMGetTypeAttributeValue(attribute);
    }

    /// <summary>
    /// The alignment of an argument in the overflow area, at least 8: the IR type's, and for a byval argument also its
    /// call-site alignment, which is its C type's (an over-aligned struct's `align 64`, where the IR type's is 1). On
    /// another pointer, `align` is the alignment of what it points to.
    /// </summary>
    private int OverflowAlignment(nint instruction, uint index, nint type)
    {
        int result = Math.Max(8, compiler.Types.Alignment(type));
        nint attribute = ByValueType(instruction, index) == 0 ? 0 : Llvm.LLVMGetCallSiteEnumAttribute(instruction, index + 1, alignKind);
        if (attribute != 0) result = Math.Max(result, checked((int)Llvm.LLVMGetEnumAttributeValue(attribute)));
        return result;
    }

    /// <summary>Where the overflow area starts: after the __va_list_tag (32 bytes) and the register save area (176), at
    /// the area's alignment.</summary>
    private int OverflowStart => (208 + alignment - 1) & -alignment;

    /// <summary>Whether the method holds a variadic call area (a frame slot, localloc or arena block).</summary>
    internal bool Allocated => storage is not null;

    /// <summary>The largest area a frame slot holds: a page, so that the area alone never makes the prolog probe the stack.</summary>
    private const int SlotLimit = 4096;

    /// <summary>
    /// Allocates the area for the function's largest variadic call: from the thread's alloca arena when
    /// <paramref name="arena"/> is set (a function with a musttail call, which must not use localloc); in a frame slot, a
    /// local of a value type of the area's size, when <paramref name="slot"/> is set and the area fits one; otherwise with
    /// localloc. A method with localloc gets a frame pointer, a stack probe and NativeAOT's stack cookie, checked on every
    /// return, also when the variadic call is on an error path it never takes (PF-24); a slot is part of the fixed frame.
    /// </summary>
    internal void Allocate(nint function, bool arena, bool slot)
    {
        int arguments = -1;
        foreach (nint instruction in Llvm.Blocks(function).SelectMany(Llvm.Instructions))
        {
            if (Llvm.LLVMGetInstructionOpcode(instruction) is not (5 or 45) || Llvm.LLVMIsFunctionVarArg(Llvm.LLVMGetCalledFunctionType(instruction)) == 0)
                continue;
            // Each argument, in a slot or the overflow area, with the padding its alignment may need there.
            int callSize = 0;
            for (uint index = 0; index < Llvm.LLVMGetNumArgOperands(instruction); index++)
            {
                nint type = ByValueType(instruction, index);
                if (type == 0) type = Llvm.LLVMTypeOf(Llvm.LLVMGetOperand(instruction, index));
                int argumentAlignment = OverflowAlignment(instruction, index, type);
                alignment = Math.Max(alignment, argumentAlignment);
                callSize = checked(callSize + (int)Math.Max(16, compiler.Types.Size(type)) + Math.Max(16, argumentAlignment));
            }
            arguments = Math.Max(arguments, callSize);
        }
        if (arguments < 0)
            return;
        int size = checked(OverflowStart + 48 + arguments);
        storage = il.DeclareLocal(typeof(nint));
        if (slot && !arena && checked(size + alignment - 1) <= SlotLimit)
        {
            // alignment - 1 bytes more, to round the start up: va_arg aligns the overflow area's pointer itself, so the
            // area's offsets hold only from an aligned start. Each call computes the address (Pack).
            this.slot = il.DeclareLocal(compiler.Types.Block(size + alignment - 1));
            return;
        }
        if (arena)
        {
            // Arena blocks are not aligned.
            il.Emit(OpCodes.Ldc_I4, size + alignment - 1);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Call, typeof(StackMemory).GetMethod(nameof(StackMemory.Allocate))!);
            AlignUp();
        }
        else
        {
            // localloc's block is 16-byte aligned.
            il.Emit(OpCodes.Ldc_I4, alignment > 16 ? size + alignment - 1 : size);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Localloc);
            if (alignment > 16) AlignUp();
        }
        il.Emit(OpCodes.Stloc, storage);
    }

    /// <summary>Rounds the address on the stack up to the area's alignment.</summary>
    private void AlignUp()
    {
        il.Emit(OpCodes.Ldc_I4, alignment - 1);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I4, -alignment);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.And);
    }

    internal void Pack(nint instruction)
    {
        if (storage is null)
            throw new InvalidOperationException("Variadic frame was not allocated.");
        if (slot is not null)
        {
            // The slot's address, rounded up to the area's alignment, at the call: entry stays free of it, and the
            // pointer is not kept in a register across the whole method.
            il.Emit(OpCodes.Ldloca, slot);
            il.Emit(OpCodes.Conv_U);
            AlignUp();
            il.Emit(OpCodes.Stloc, storage);
        }
        uint fixedCount = Llvm.LLVMCountParamTypes(Llvm.LLVMGetCalledFunctionType(instruction));
        int general = 0;
        int floating = 0;
        long overflow = 0;
        int firstGeneral = 0;
        int firstFloating = 48;
        long firstOverflow = 0;
        for (uint index = 0; index < Llvm.LLVMGetNumArgOperands(instruction); index++)
        {
            if (index == fixedCount)
            {
                firstGeneral = general * 8;
                firstFloating = 48 + floating * 16;
                firstOverflow = overflow;
            }
            nint operand = Llvm.LLVMGetOperand(instruction, index);
            nint type = Llvm.LLVMTypeOf(operand);
            nint byValue = ByValueType(instruction, index);
            if (byValue != 0)
            {
                // A byval argument points at an aggregate the ABI passes in memory, so it takes no register. A fixed one
                // reaches the callee as its pointer parameter; a variadic one is copied into the overflow area, where
                // the callee's va_arg reads it.
                if (index < fixedCount) continue;
                int argumentAlignment = OverflowAlignment(instruction, index, byValue);
                overflow = (overflow + argumentAlignment - 1) & -(long)argumentAlignment;
                il.Emit(OpCodes.Ldloc, storage);
                emitter.Offset(OverflowStart + overflow);
                emitter.Load(operand);
                il.Emit(OpCodes.Ldc_I8, compiler.Types.Size(byValue));
                il.Emit(OpCodes.Call, typeof(Memory).GetMethod(nameof(Memory.Copy))!);
                il.Emit(OpCodes.Pop);
                overflow += (compiler.Types.Size(byValue) + 7) & -8L;
                continue;
            }
            if (TypeSystem.IsAggregate(type))
            {
                // Clang passes a small aggregate as the eightbytes x86-64 loads into registers, one element each.
                List<(long Offset, long Size, bool Floating)>? eightbytes = Eightbytes(type);
                int generalNeeded = eightbytes?.Count(e => !e.Floating) ?? 0, floatingNeeded = eightbytes?.Count(e => e.Floating) ?? 0;
                if (eightbytes is not null && general + generalNeeded <= 6 && floating + floatingNeeded <= 8)
                {
                    if (index < fixedCount) { general += generalNeeded; floating += floatingNeeded; continue; }
                    LocalBuilder copy = il.DeclareLocal(compiler.Types.Map(type));
                    emitter.Load(operand);
                    il.Emit(OpCodes.Stloc, copy);
                    foreach ((long elementOffset, long elementSize, bool isFloating) in eightbytes)
                    {
                        il.Emit(OpCodes.Ldloc, storage);
                        emitter.Offset(isFloating ? 32 + 48 + floating++ * 16 : 32 + general++ * 8);
                        il.Emit(OpCodes.Ldloca, copy);
                        il.Emit(OpCodes.Conv_U);
                        emitter.Offset(elementOffset);
                        il.Emit(OpCodes.Ldc_I8, elementSize);
                        il.Emit(OpCodes.Call, typeof(Memory).GetMethod(nameof(Memory.Copy))!);
                        il.Emit(OpCodes.Pop);
                    }
                    continue;
                }
                if (index < fixedCount) continue;
                int argumentAlignment = OverflowAlignment(instruction, index, type);
                overflow = (overflow + argumentAlignment - 1) & -(long)argumentAlignment;
                il.Emit(OpCodes.Ldloc, storage);
                emitter.Offset(OverflowStart + overflow);
                emitter.Load(operand);
                emitter.StoreMemory(type);
                overflow += (compiler.Types.Size(type) + 7) & -8L;
                continue;
            }
            long offset;
            if (TypeSystem.Kind(type) is 2 or 3 && floating < 8)
                offset = 32 + 48 + floating++ * 16;
            else if (TypeSystem.Kind(type) is 8 or 12 && general + (TypeSystem.Width(type) > 64 ? 2 : 1) <= 6)
            {
                offset = 32 + general * 8;
                general += TypeSystem.Width(type) > 64 ? 2 : 1;
            }
            else
            {
                // A fixed argument in memory reaches the callee as its parameter, so it takes no room here.
                if (index < fixedCount) continue;
                int argumentAlignment = OverflowAlignment(instruction, index, type);
                overflow = (overflow + argumentAlignment - 1) & -(long)argumentAlignment;
                offset = OverflowStart + overflow;
                overflow += (compiler.Types.Size(type) + 7) & -8L;
            }
            // A fixed argument takes its register slot, as native code passes it, so the variadic ones follow it; the
            // callee reads it from its parameter, never from the slot.
            if (index < fixedCount) continue;
            il.Emit(OpCodes.Ldloc, storage);
            emitter.Offset(offset);
            emitter.Load(operand);
            if (TypeSystem.Kind(type) == 8 && TypeSystem.Width(type) <= 32)
            {
                il.Emit(OpCodes.Conv_U8);
                il.Emit(OpCodes.Stind_I8);
            }
            else
                emitter.StoreMemory(type);
        }
        if (Llvm.LLVMGetNumArgOperands(instruction) == fixedCount)
        {
            firstGeneral = general * 8;
            firstFloating = 48 + floating * 16;
            firstOverflow = overflow;
        }
        il.Emit(OpCodes.Ldloc, storage);
        il.Emit(OpCodes.Ldc_I4, firstGeneral);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldloc, storage);
        emitter.Offset(4);
        il.Emit(OpCodes.Ldc_I4, firstFloating);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldloc, storage);
        emitter.Offset(8);
        il.Emit(OpCodes.Ldloc, storage);
        emitter.Offset(OverflowStart + firstOverflow);
        il.Emit(OpCodes.Stind_I);
        il.Emit(OpCodes.Ldloc, storage);
        emitter.Offset(16);
        il.Emit(OpCodes.Ldloc, storage);
        emitter.Offset(32);
        il.Emit(OpCodes.Stind_I);
    }

    /// <summary>
    /// The register slots of an aggregate Clang coerced for register passing: each element is an integer, pointer,
    /// float, double or small vector that fills at most one eightbyte, each in a slot of its own. A vector of up to 16
    /// bytes, of any lane type, is one floating-point slot: x86-64 classifies a 16-byte vector as SSE and SSEUP, one XMM
    /// register, which va_arg reads whole from one 16-byte slot. Null when the aggregate is of another shape, which
    /// x86-64 passes in memory.
    /// </summary>
    private List<(long Offset, long Size, bool Floating)>? Eightbytes(nint type)
    {
        if (compiler.Types.Size(type) > 16) return null;
        List<(long, long, bool)> result = [];
        int kind = TypeSystem.Kind(type);
        if (kind == 13)
            return TypeSystem.Kind(Llvm.LLVMGetElementType(type)) is 2 or 3 or 8 ? [(0, compiler.Types.Size(type), true)] : null;
        uint count = kind == 10 ? Llvm.LLVMCountStructElementTypes(type) : checked((uint)Llvm.LLVMGetArrayLength2(type));
        for (uint index = 0; index < count; index++)
        {
            nint element = kind == 10 ? Llvm.LLVMStructGetTypeAtIndex(type, index) : Llvm.LLVMGetElementType(type);
            long offset = kind == 10 ? compiler.Types.Offset(type, index) : index * compiler.Types.Size(element);
            long size = compiler.Types.Size(element);
            int elementKind = TypeSystem.Kind(element);
            bool floating = elementKind is 2 or 3 || elementKind == 13 && TypeSystem.Kind(Llvm.LLVMGetElementType(element)) is 2 or 3;
            if (size > 8 || offset / 8 != (offset + size - 1) / 8 || elementKind is not (2 or 3 or 8 or 12 or 13)) return null;
            // Two elements in one eightbyte (`{ float, float }`) share its slot; integers make it general.
            if (result.Count > 0 && result[^1].Item1 / 8 == offset / 8)
                result[^1] = (result[^1].Item1, offset + size - result[^1].Item1, result[^1].Item3 && floating);
            else
                result.Add((offset, size, floating));
        }
        return result;
    }

    internal void Load() => il.Emit(OpCodes.Ldloc, storage ?? throw new InvalidOperationException("No variadic storage."));
}
