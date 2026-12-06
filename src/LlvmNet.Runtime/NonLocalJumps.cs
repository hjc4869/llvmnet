namespace LlvmNet.Runtime;

public sealed class NonLocalJumpException(long frame, int site, int value, nint stackPosition) : Exception
{
    public long Frame { get; } = frame;
    public int Site { get; } = site;
    public int Value { get; } = value;
    public nint StackPosition { get; } = stackPosition;
}

public static unsafe class NonLocalJumps
{
    private static long nextFrame;
    private static nint signalMask;

    public static long NewFrame() => Interlocked.Increment(ref nextFrame);

    public static int Save(nint buffer, long frame, int site, int saveMask, int system, nint stackPosition)
    {
        // The int at offset 12 records which signal mask was saved: 0 none, 1 the native one (system mode), 2 the host's (portable mode).
        *(long*)buffer = frame;
        *(int*)(buffer + 8) = site;
        *(int*)(buffer + 12) = saveMask == 0 ? 0 : system != 0 ? 1 : 2;
        *(nint*)(buffer + 16) = stackPosition;
        if (*(int*)(buffer + 12) == 2) *(ulong*)(buffer + 24) = HostSyscalls.BlockedSignals;
        else if (*(int*)(buffer + 12) == 1)
        {
            var mask = (delegate* unmanaged[Cdecl]<int, nint, nint, int>)SystemAbi.Symbol(ref signalMask, "libc.so.6", "pthread_sigmask");
            if (mask(0, 0, buffer + 24) != 0)
                throw new InvalidOperationException("Cannot save the signal mask for sigsetjmp.");
        }
        return 0;
    }

    [CExport("longjmp"), CExport("_longjmp"), CExport("siglongjmp"), CExport("__longjmp_chk")]
    public static void Jump(nint buffer, int value)
    {
        long frame = *(long*)buffer;
        int site = *(int*)(buffer + 8);
        nint stackPosition = *(nint*)(buffer + 16);
        if (*(int*)(buffer + 12) == 2) HostSyscalls.BlockedSignals = *(ulong*)(buffer + 24);
        else if (*(int*)(buffer + 12) == 1)
        {
            var mask = (delegate* unmanaged[Cdecl]<int, nint, nint, int>)SystemAbi.Symbol(ref signalMask, "libc.so.6", "pthread_sigmask");
            if (mask(2, buffer + 24, 0) != 0)
                throw new InvalidOperationException("Cannot restore the signal mask for siglongjmp.");
        }
        throw new NonLocalJumpException(frame, site, value == 0 ? 1 : value, stackPosition);
    }
}
