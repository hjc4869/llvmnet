using System.Runtime.Intrinsics;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed class Simd128Tests
{
    [Fact]
    public void NarrowingsSaturateLikeWebAssembly()
    {
        // wasm i16x8.narrow_i32x4_s, i8x16.narrow_i16x8_s and u8x16.narrow_i16x8_u read their lanes as signed (review 3.24).
        Vector128<int> wide = Vector128.Create(int.MinValue, -32769, 32767, 70000);
        Assert.Equal(Vector128.Create((short)-32768, -32768, 32767, 32767, -32768, -32768, 32767, 32767),
            Simd128.NarrowInt32(wide.AsByte(), wide.AsByte()).AsInt16());
        Vector128<short> half = Vector128.Create((short)-32768, -129, -128, -1, 0, 127, 255, 256);
        Assert.Equal(Vector128.Create((sbyte)-128, -128, -128, -1, 0, 127, 127, 127, -128, -128, -128, -1, 0, 127, 127, 127),
            Simd128.NarrowInt16(half.AsByte(), half.AsByte()).AsSByte());
        Assert.Equal(Vector128.Create((byte)0, 0, 0, 0, 0, 127, 255, 255, 0, 0, 0, 0, 0, 127, 255, 255),
            Simd128.NarrowUInt16(half.AsByte(), half.AsByte()));
    }
}
