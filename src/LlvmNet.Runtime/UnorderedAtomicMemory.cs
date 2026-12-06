namespace LlvmNet.Runtime;

/// <summary>
/// The element.unordered.atomic forms of llvm.memcpy, llvm.memmove and llvm.memset: each element, of 1, 2, 4 or 8 bytes,
/// is read and written as one access, so that no other thread sees a torn element (LangRef), which a block copy does not
/// promise. Native code calls __llvm_mem*_element_unordered_atomic_N for them, which a managed runtime such as a JVM
/// provides, not the C library (BE-49).
/// </summary>
public static unsafe class UnorderedAtomicMemory
{
    /// <summary>Copies <paramref name="length"/> bytes as elements; overlapping blocks are copied as memmove copies them.</summary>
    public static void Copy(nint destination, nint source, long length, int elementSize)
    {
        long count = length / elementSize;
        bool backward = (nuint)destination > (nuint)source && (nuint)destination - (nuint)source < (nuint)length;
        for (long step = 0; step < count; step++)
        {
            long offset = (backward ? count - 1 - step : step) * elementSize;
            nint to = destination + (nint)offset, from = source + (nint)offset;
            switch (elementSize)
            {
                case 1: Volatile.Write(ref *(byte*)to, Volatile.Read(ref *(byte*)from)); break;
                case 2: Volatile.Write(ref *(ushort*)to, Volatile.Read(ref *(ushort*)from)); break;
                case 4: Volatile.Write(ref *(uint*)to, Volatile.Read(ref *(uint*)from)); break;
                case 8: Volatile.Write(ref *(ulong*)to, Volatile.Read(ref *(ulong*)from)); break;
                default: throw new ArgumentOutOfRangeException(nameof(elementSize));
            }
        }
    }

    /// <summary>Sets <paramref name="length"/> bytes to the byte <paramref name="value"/>, element by element.</summary>
    public static void Set(nint destination, int value, long length, int elementSize)
    {
        ulong pattern = (byte)value * 0x0101010101010101UL;
        long count = length / elementSize;
        for (long index = 0; index < count; index++)
        {
            nint to = destination + (nint)(index * elementSize);
            switch (elementSize)
            {
                case 1: Volatile.Write(ref *(byte*)to, (byte)pattern); break;
                case 2: Volatile.Write(ref *(ushort*)to, (ushort)pattern); break;
                case 4: Volatile.Write(ref *(uint*)to, (uint)pattern); break;
                case 8: Volatile.Write(ref *(ulong*)to, pattern); break;
                default: throw new ArgumentOutOfRangeException(nameof(elementSize));
            }
        }
    }
}
