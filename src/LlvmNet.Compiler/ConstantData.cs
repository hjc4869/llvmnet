namespace LlvmNet;

internal sealed unsafe class ConstantData
{
    internal const int ChunkSize = 1 << 20;

    internal long Size { get; }
    // Only chunks that receive a nonzero byte are stored, keyed by chunk index, so zero-filled parts of
    // large globals cost nothing and globals beyond 2 GB do not need a single array.
    internal SortedDictionary<long, byte[]> Chunks { get; } = [];
    internal List<(long Offset, nint Value)> Relocations { get; } = [];
    private readonly TypeSystem types;

    internal ConstantData(TypeSystem types, nint value)
    {
        this.types = types;
        Size = Math.Max(1, types.Size(Llvm.LLVMTypeOf(value)));
        Write(value, 0);
    }

    private void Write(nint value, long offset)
    {
        if (Llvm.LLVMIsNull(value) != 0 || Llvm.LLVMIsUndef(value) != 0 || Llvm.LLVMIsPoison(value) != 0)
            return;
        nint type = Llvm.LLVMTypeOf(value);
        // An array or vector of 8- to 64-bit integers or of floating-point values: its bytes as LLVM holds them, which is
        // their layout in memory on the little-endian targets (review 5.1).
        if (Llvm.LLVMIsAConstantDataSequential(value) != 0)
        {
            byte* data = (byte*)Llvm.LLVMGetRawDataValues(value, out nuint size);
            for (long done = 0; done < (long)size; done += 1 << 30)
                Copy(checked(offset + done), new ReadOnlySpan<byte>(data + done, (int)Math.Min((long)size - done, 1 << 30)));
            return;
        }
        // A constant expression of a vector or aggregate type (a bitcast of an address to a vector) has no elements to
        // read: the initializer computes and stores it as a whole, as it does a scalar address (review 1.6).
        if (TypeSystem.IsAggregate(type) && Llvm.LLVMIsAConstantExpr(value) == 0)
        {
            if (TypeSystem.Kind(type) == 13 && TypeSystem.Width(Llvm.LLVMGetElementType(type)) is int width &&
                width > 0 && width is not (8 or 16 or 32 or 64 or 128))
            {
                for (uint index = 0; index < types.ElementCount(type); index++)
                {
                    nint element = Llvm.LLVMGetAggregateElement(value, index);
                    if (element == 0)
                        throw new NotSupportedException($"Unsupported constant initializer element: {Llvm.Print(value)}");
                    if (Llvm.LLVMIsNull(element) != 0 || Llvm.LLVMIsUndef(element) != 0 || Llvm.LLVMIsPoison(element) != 0)
                        continue;
                    byte[] bits = Llvm.Bits(element);
                    for (int bit = 0; bit < width; bit++)
                    {
                        long position = checked((long)index * width + bit);
                        Or(checked(offset + position / 8), (byte)(((bits[bit / 8] >> (bit % 8)) & 1) << (int)(position % 8)));
                    }
                }
                return;
            }
            for (uint index = 0; index < types.ElementCount(type); index++)
            {
                (_, long elementOffset) = types.Element(type, index);
                nint element = Llvm.LLVMGetAggregateElement(value, index);
                if (element == 0)
                    throw new NotSupportedException($"Unsupported constant initializer element: {Llvm.Print(value)}");
                Write(element, checked(offset + elementOffset));
            }
            return;
        }
        if (Llvm.LLVMIsAConstantInt(value) != 0 || Llvm.LLVMIsAConstantFP(value) != 0)
        {
            Copy(offset, Llvm.Bits(value));
            return;
        }
        Relocations.Add((offset, value));
    }

    private byte[] Chunk(long offset)
    {
        long index = offset / ChunkSize;
        if (!Chunks.TryGetValue(index, out byte[]? chunk))
            Chunks[index] = chunk = new byte[Math.Min(ChunkSize, Size - index * ChunkSize)];
        return chunk;
    }

    private void Or(long offset, byte bits)
    {
        if (bits != 0)
            Chunk(offset)[offset % ChunkSize] |= bits;
    }

    private void Copy(long offset, ReadOnlySpan<byte> bytes)
    {
        if (!bytes.ContainsAnyExcept((byte)0))
            return;
        while (!bytes.IsEmpty)
        {
            byte[] chunk = Chunk(offset);
            int start = (int)(offset % ChunkSize);
            int count = Math.Min(bytes.Length, chunk.Length - start);
            bytes[..count].CopyTo(chunk.AsSpan(start));
            offset += count;
            bytes = bytes[count..];
        }
    }
}
