using System.Diagnostics;
using System.Threading;

namespace TabDock.Services;

/// <summary>
/// Process-entry monotonic timestamps for startup latency instrumentation.
/// Captured in <see cref="Program.Main"/> before WPF or XAML initialization.
/// </summary>
public static class StartupMetrics
{
    private static long _processEntryTimestamp = Stopwatch.GetTimestamp();
    private static long _firstPaintTimestamp;
    private static long _startupCompleteTimestamp;

    public static long ProcessEntryTimestamp => Volatile.Read(ref _processEntryTimestamp);

    public static void MarkProcessEntry()
    {
        Volatile.Write(ref _processEntryTimestamp, Stopwatch.GetTimestamp());
        Volatile.Write(ref _firstPaintTimestamp, 0);
        Volatile.Write(ref _startupCompleteTimestamp, 0);
    }

    public static double MarkFirstPaint()
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _firstPaintTimestamp, now, 0);
        long recorded = Volatile.Read(ref _firstPaintTimestamp);
        return Stopwatch.GetElapsedTime(ProcessEntryTimestamp, recorded).TotalMilliseconds;
    }

    public static double MarkStartupComplete()
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.CompareExchange(ref _startupCompleteTimestamp, now, 0);
        long recorded = Volatile.Read(ref _startupCompleteTimestamp);
        return Stopwatch.GetElapsedTime(ProcessEntryTimestamp, recorded).TotalMilliseconds;
    }

    public static double? FirstPaintMs
    {
        get
        {
            long ts = Volatile.Read(ref _firstPaintTimestamp);
            return ts == 0 ? null : Stopwatch.GetElapsedTime(ProcessEntryTimestamp, ts).TotalMilliseconds;
        }
    }

    public static double? StartupCompleteMs
    {
        get
        {
            long ts = Volatile.Read(ref _startupCompleteTimestamp);
            return ts == 0 ? null : Stopwatch.GetElapsedTime(ProcessEntryTimestamp, ts).TotalMilliseconds;
        }
    }
}
