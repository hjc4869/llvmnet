using System.Numerics;
using System.Runtime.InteropServices;
using LlvmNet.Runtime;

namespace LlvmNet.UnitTests;

public sealed unsafe class WideIntegerTests
{
    [Fact]
    public void ByteSwapUsesTheValueWidth()
    {
        Assert.Equal((UInt128)0x0201, WideInteger.ByteSwap(0x0102, 16));
        Assert.Equal(new UInt128(0x0f0e0d0c0b0a0908, 0x0706050403020100), WideInteger.ByteSwap(new UInt128(0x0001020304050607, 0x08090a0b0c0d0e0f), 128));
    }

    [Theory]
    [InlineData(0xff, 8, -1)]
    [InlineData(0x7f, 8, 127)]
    [InlineData(0x1, 1, -1)]
    [InlineData(0xfffff, 20, -1)]
    public void SignExtension(long bits, int width, long expected) =>
        Assert.Equal(expected, WideInteger.Low(WideInteger.ExtendSign((UInt128)(ulong)bits, width)));

    [Fact]
    public void OversizedShiftsArePoisonNotATrap()
    {
        // Review 1.55: Clang -O2 speculates `n < 128 ? x << n : 0` into the shift and a select.
        UInt128 minusForty = WideInteger.Mask(unchecked((UInt128)(Int128)(-40)), 96);
        Assert.Equal(UInt128.Zero, WideInteger.Binary(1, 128, 20, 128));
        Assert.Equal(UInt128.Zero, WideInteger.Binary(UInt128.MaxValue, new UInt128(1, 0), 21, 128));
        Assert.Equal(UInt128.Zero, WideInteger.Binary(1, 96, 20, 96));
        Assert.Equal(WideInteger.Mask(UInt128.MaxValue, 96), WideInteger.Binary(minusForty, 300, 22, 96));
        Assert.Equal((UInt128)8, WideInteger.Binary(1, 3, 20, 128));
        Assert.Equal(WideInteger.Mask(unchecked((UInt128)(Int128)(-5)), 96), WideInteger.Binary(minusForty, 3, 22, 96));
    }

    [Fact]
    public void CountsAreBoundedByWidth()
    {
        Assert.Equal((UInt128)3, WideInteger.CountBits(0b1011, 80, 0));
        Assert.Equal((UInt128)76, WideInteger.CountBits(0b1011, 80, 1));
        Assert.Equal((UInt128)80, WideInteger.CountBits(0, 80, 2));
        Assert.Equal((UInt128)80, WideInteger.CountBits(0, 80, 1));
    }

    [Fact]
    public void OddWidthStoresTouchOnlyTheirBytes()
    {
        nint memory = (nint)NativeMemory.Alloc(16);
        try
        {
            new Span<byte>((void*)memory, 16).Fill(0xaa);
            WideInteger.Write(memory, UInt128.MaxValue, 72);
            byte[] bytes = new Span<byte>((void*)memory, 16).ToArray();
            Assert.All(bytes[..9], value => Assert.Equal(0xff, value));
            Assert.All(bytes[9..], value => Assert.Equal(0xaa, value));
            Assert.Equal((UInt128.One << 72) - 1, WideInteger.Read(memory, 72));
        }
        finally { NativeMemory.Free((void*)memory); }
    }

    [Fact]
    public void PackedLanesRoundTrip()
    {
        nint memory = (nint)NativeMemory.AllocZeroed(8);
        try
        {
            for (int lane = 0; lane < 16; lane++) WideInteger.WritePacked(memory, lane, (UInt128)(lane % 2), 1);
            Assert.Equal(0xaaaa, *(ushort*)memory);
            for (int lane = 0; lane < 16; lane++) Assert.Equal((UInt128)(lane % 2), WideInteger.ReadPacked(memory, lane, 1));
        }
        finally { NativeMemory.Free((void*)memory); }
    }
    /// <summary>Review 5.10: the swaps, reversals, saturating sums and overflow checks without BigInteger or loops per
    /// bit, against a BigInteger reference over edge and random values of widths that are and are not 64-bit multiples.</summary>
    [Fact]
    public void AllocationFreeHelpersMatchABigIntegerReference()
    {
        var random = new Random(5_10);
        nint destination = (nint)NativeMemory.AllocZeroed(32);
        try
        {
            foreach (int width in new[] { 65, 80, 96, 100, 112, 127, 128 })
            {
                BigInteger modulus = BigInteger.One << width;
                UInt128 umax = WideInteger.Mask(UInt128.MaxValue, width);
                var values = new List<UInt128> { 0, 1, 2, umax, umax >> 1, (umax >> 1) + 1, umax - 1, (UInt128)ulong.MaxValue };
                for (int index = 0; index < 40; index++)
                    values.Add(WideInteger.Mask(new UInt128((ulong)random.NextInt64() << 1 ^ (ulong)random.Next(), (ulong)random.NextInt64() << 1 ^ (ulong)random.Next()), width));
                foreach (UInt128 left in values)
                {
                    if (width % 16 == 0) Assert.Equal(SwapBytes(left, width), WideInteger.ByteSwap(left, width));
                    Assert.Equal(ReverseBits(left, width), WideInteger.Operation(left, 0, 0, 5, width));
                    foreach (UInt128 right in values.Take(12))
                    {
                        BigInteger sl = Signed(left, width), sr = Signed(right, width);
                        BigInteger smin = -(modulus >> 1), smax = (modulus >> 1) - 1;
                        Assert.Equal(Wrap(BigInteger.Clamp(sl + sr, smin, smax), modulus), WideInteger.Operation(left, right, 0, 8, width));
                        Assert.Equal(Wrap(BigInteger.Clamp(sl - sr, smin, smax), modulus), WideInteger.Operation(left, right, 0, 10, width));
                        for (int operation = 0; operation < 3; operation++)
                            foreach (bool signed in new[] { false, true })
                            {
                                BigInteger first = signed ? sl : (BigInteger)left, second = signed ? sr : (BigInteger)right;
                                BigInteger exact = operation switch { 0 => first + second, 1 => first - second, _ => first * second };
                                bool overflow = signed ? exact < smin || exact > smax : exact < 0 || exact >= modulus;
                                WideInteger.Overflow(operation, signed ? 1 : 0, width, left, right, destination, 16);
                                Assert.Equal(Wrap(exact, modulus), WideInteger.Read(destination, width));
                                Assert.Equal(overflow ? 1 : 0, *(byte*)(destination + 16));
                            }
                    }
                }
            }
        }
        finally { NativeMemory.Free((void*)destination); }
    }

    private static BigInteger Signed(UInt128 value, int width) =>
        (value >> (width - 1) & 1) != 0 ? (BigInteger)value - (BigInteger.One << width) : (BigInteger)value;

    private static UInt128 Wrap(BigInteger value, BigInteger modulus) => (UInt128)(((value % modulus) + modulus) % modulus);

    private static UInt128 SwapBytes(UInt128 value, int width)
    {
        UInt128 result = 0;
        for (int offset = 0; offset < width; offset += 8, value >>= 8) result = result << 8 | (value & 255);
        return result;
    }

    private static UInt128 ReverseBits(UInt128 value, int width)
    {
        UInt128 result = 0;
        for (int bit = 0; bit < width; bit++)
            if ((value >> bit & 1) != 0) result |= UInt128.One << (width - 1 - bit);
        return result;
    }
}
