using System.Runtime.InteropServices;

namespace RelayLink.Transport;

public interface ISuspendAwareClock
{
    bool IsSupported { get; }
    long NowMilliseconds();
}

/// <summary>
/// Monotonic clock that keeps advancing across OS suspend/sleep cycles.
/// Platforms without a verified suspend-aware monotonic source report IsSupported = false.
/// </summary>
public sealed class SystemSuspendAwareClock : ISuspendAwareClock
{
    private const int LinuxClockBoottime = 7;
    private const int DarwinClockMonotonic = 6;

    public static SystemSuspendAwareClock Shared { get; } = new();

    public bool IsSupported { get; }

    private SystemSuspendAwareClock()
    {
        IsSupported = TryReadRawMilliseconds(out _);
    }

    public long NowMilliseconds()
    {
        if (!TryReadRawMilliseconds(out var now))
            throw new PlatformNotSupportedException("Suspend-aware monotonic clock is unavailable on this platform.");
        return now;
    }

    private static bool TryReadRawMilliseconds(out long milliseconds)
    {
        if (OperatingSystem.IsWindows())
        {
            milliseconds = Environment.TickCount64;
            return true;
        }
        if (OperatingSystem.IsLinux())
        {
            if (LinuxClockGetTime(LinuxClockBoottime, out var ts) == 0)
            {
                milliseconds = checked(ts.Seconds * 1000L + ts.Nanoseconds / 1_000_000L);
                return true;
            }
            milliseconds = 0;
            return false;
        }
        if (OperatingSystem.IsMacOS())
        {
            if (DarwinClockGetTime(DarwinClockMonotonic, out var ts) == 0)
            {
                milliseconds = checked(ts.Seconds * 1000L + ts.Nanoseconds / 1_000_000L);
                return true;
            }
            milliseconds = 0;
            return false;
        }
        milliseconds = 0;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
    private static extern int LinuxClockGetTime(int clockId, out Timespec tp);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "clock_gettime", SetLastError = true)]
    private static extern int DarwinClockGetTime(int clockId, out Timespec tp);
}
