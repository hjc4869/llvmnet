using System.Diagnostics;
using static LlvmNet.Runtime.Linux;

namespace LlvmNet.Runtime;

/// <summary>
/// Clocks, sleeping and entropy. .NET has no per-thread CPU clock, so CLOCK_THREAD_CPUTIME_ID reports the process's CPU time.
/// </summary>
public static unsafe partial class HostSyscalls
{
    private static TimeSpan Monotonic => TimeSpan.FromTicks((long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency)));

    private static TimeSpan? ClockValue(int clock)
    {
        switch (clock)
        {
            case CLOCK_REALTIME or CLOCK_REALTIME_COARSE:
                return DateTime.UtcNow - DateTime.UnixEpoch;
            case CLOCK_MONOTONIC or CLOCK_MONOTONIC_RAW or CLOCK_MONOTONIC_COARSE or CLOCK_BOOTTIME:
                return Monotonic;
            case CLOCK_PROCESS_CPUTIME_ID or CLOCK_THREAD_CPUTIME_ID:
                using (Process process = Process.GetCurrentProcess()) return process.TotalProcessorTime;
            default:
                return null;
        }
    }

    private static long ClockTime(int clock, Timespec* result)
    {
        if (ClockValue(clock) is not TimeSpan value) return -EINVAL;
        *result = Timespec.From(value);
        return 0;
    }

    private static long ClockResolution(int clock, Timespec* result)
    {
        if (ClockValue(clock) is null) return -EINVAL;
        if (result != null) *result = new Timespec { Seconds = 0, Nanoseconds = 100 };   // the 100 ns tick of .NET clocks
        return 0;
    }

    private static long Sleep(Timespec* request, Timespec* remaining)
    {
        if (request->Duration is not TimeSpan duration) return -EINVAL;
        return SleepUntil(DeadlineAfter(duration), remaining);
    }

    /// <summary>
    /// Sleeps until the deadline. The interrupt pthread_cancel sends ends the sleep with -EINTR (see
    /// <see cref="Syscall"/>), after the time left is written to <paramref name="remaining"/>, as Linux does for a relative
    /// sleep: musl's sleep and a program that resumes the sleep read it.
    /// </summary>
    private static long SleepUntil(long deadline, Timespec* remaining)
    {
        try
        {
            for (int milliseconds; (milliseconds = MillisecondsUntil(deadline)) > 0;) Thread.Sleep(milliseconds);
        }
        catch (ThreadInterruptedException)
        {
            if (remaining != null)
                *remaining = Timespec.From(TimeSpan.FromSeconds(Math.Max(0, deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency));
            throw;
        }
        return 0;
    }

    /// <summary>
    /// The Stopwatch timestamp a wait of the given length ends at. Thread.Sleep and Monitor.Wait can return early, but
    /// sleeps and futex waits must last at least their timeout (libc++'s condition_variable::wait_for treats an early
    /// return as no timeout), so waits repeat until this deadline has passed.
    /// </summary>
    private static long DeadlineAfter(TimeSpan wait) =>
        Stopwatch.GetTimestamp() + (long)Math.Clamp(wait.TotalSeconds * Stopwatch.Frequency, 0, long.MaxValue / 2);

    /// <summary>Milliseconds until the deadline, rounded up; 0 once it has passed.</summary>
    private static int MillisecondsUntil(long deadline)
    {
        long remaining = deadline - Stopwatch.GetTimestamp();
        return remaining <= 0 ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
    }

    /// <summary>
    /// clock_nanosleep. As on Linux, the raw and coarse clocks cannot be slept on (EOPNOTSUPP), nor a thread's CPU clock
    /// (EINVAL), and flags other than TIMER_ABSTIME are ignored; an absolute sleep reports no time left.
    /// </summary>
    private static long ClockSleep(int clock, int flags, Timespec* request, Timespec* remaining)
    {
        if (clock is CLOCK_MONOTONIC_RAW or CLOCK_REALTIME_COARSE or CLOCK_MONOTONIC_COARSE) return -EOPNOTSUPP;
        if (clock is CLOCK_THREAD_CPUTIME_ID || ClockValue(clock) is not TimeSpan now) return -EINVAL;
        if (request->Duration is not TimeSpan duration) return -EINVAL;
        bool absolute = (flags & TIMER_ABSTIME) != 0;
        if (absolute) duration -= now;
        return SleepUntil(DeadlineAfter(duration), absolute ? null : remaining);
    }

    private static long TimeOfDay(long* result)
    {
        if (result == null) return 0;
        long ticks = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks;
        result[0] = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long remainder);
        result[1] = remainder / 10;
        return 0;
    }

    private static long Time(long* result)
    {
        long seconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (result != null) *result = seconds;
        return seconds;
    }

    /// <summary>
    /// getrandom: as on Linux, the length is unsigned, at most 33554431 bytes come from one call, and unknown flags or
    /// GRND_INSECURE with GRND_RANDOM fail with EINVAL. The host's generator never blocks, so GRND_NONBLOCK changes nothing.
    /// </summary>
    private static long Random(byte* buffer, ulong length, int flags)
    {
        if ((flags & ~(GRND_NONBLOCK | GRND_RANDOM | GRND_INSECURE)) != 0 || (flags & (GRND_RANDOM | GRND_INSECURE)) == (GRND_RANDOM | GRND_INSECURE))
            return -EINVAL;
        int count = (int)Math.Min(length, 33554431);
        HostRandom.Fill(new Span<byte>(buffer, count));
        return count;
    }
}
