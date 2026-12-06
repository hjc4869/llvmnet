using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed unsafe class VectorsTests
{
    /// <summary>
    /// Review 2.5: on ARM64 the short loads and the lower narrowings return ToVector128Unsafe or CreateScalarUnsafe of
    /// ldr d, ldr s, xtn, sqxtn, uqxtn or fcvtn, which zero bits 64 to 127 of their register; VectorEmitter.ZeroAbove,
    /// Gather and Vectors.SumAbsoluteDifferences need those lanes zero. The loop keeps vectors with every upper lane set
    /// live around the helpers, through tier 0, OSR and tier 1, so a register that kept them would show here.
    /// </summary>
    [Fact]
    public void ShortLoadsAndLowerNarrowingsZeroTheUpperLanes()
    {
        byte* memory = stackalloc byte[32];
        for (int index = 0; index < 32; index++) memory[index] = (byte)(0x80 | index);
        Vector128<byte> dirty = Vector128.Create((byte)0xff);
        for (int round = 0; round < 3000; round++)
        {
            dirty += Vector128.Create((byte)round);
            Vector128<byte> eight = Vectors.Load((nint)memory, 8), four = Vectors.Load((nint)memory + 4, 4);
            Vector128<byte> twelve = Vectors.Load((nint)memory + 1, 12);
            Upper(eight, 8, dirty);
            Upper(four, 4, dirty);
            Upper(twelve, 12, dirty);
            Upper(Vectors.NarrowLower(dirty.AsUInt16()), 8, dirty);
            Upper(Vectors.NarrowLower(dirty.AsInt16()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowLower(dirty.AsInt32()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowLower(dirty.AsUInt32()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowLower(dirty.AsInt64()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowLower(dirty.AsUInt64()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowLower(Vector128.Create(1.5, -2.25)).AsByte(), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsInt16()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsUInt16()), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsInt32()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsUInt32()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsInt64()).AsByte(), 8, dirty);
            Upper(Vectors.NarrowWithSaturationLower(dirty.AsUInt64()).AsByte(), 8, dirty);
        }
        Assert.Equal(0x80, Vectors.Load((nint)memory, 8).GetElement(0));
        Assert.Equal(0x84, Vectors.Load((nint)memory + 4, 4).GetElement(0));
        Assert.Equal(0x8c, Vectors.Load((nint)memory + 1, 12).GetElement(11));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Upper(Vector128<byte> value, int bytes, Vector128<byte> dirty)
    {
        // Every byte at or above the loaded size is zero; the dirty vector stays live across the check.
        Vector128<byte> above = Vector128.GreaterThanOrEqual(Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15), Vector128.Create((byte)bytes));
        if (((value & above) | (dirty & Vector128<byte>.Zero)) != Vector128<byte>.Zero)
            Assert.Fail($"lanes {bytes} and up are not zero: {value}");
    }
}
