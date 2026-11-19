using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlassWeather.Widget;

// Thread.Sleep has ~15.6 ms granularity; a high-resolution waitable timer (Windows 10 1803+) sleeps to ~0.5 ms
// without raising the system-wide timer resolution.
internal static class PreciseSleep
{
    [DllImport("kernel32", SetLastError = true)] static extern nint CreateWaitableTimerExW(nint attr, nint name, uint flags, uint access);
    [DllImport("kernel32")] static extern bool SetWaitableTimer(nint h, ref long due, int period, nint cb, nint arg, bool resume);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(nint h, uint ms);
    const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2, TIMER_ALL_ACCESS = 0x1F0003;

    [ThreadStatic] static nint _timer;

    public static void Until(long qpcDeadline)
    {
        long now = Stopwatch.GetTimestamp();
        if (qpcDeadline <= now) return;
        if (_timer == 0) _timer = CreateWaitableTimerExW(0, 0, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        long due100ns = -(long)((qpcDeadline - now) * 10_000_000.0 / Stopwatch.Frequency);   // negative = relative
        if (_timer != 0 && SetWaitableTimer(_timer, ref due100ns, 0, 0, 0, false)) WaitForSingleObject(_timer, 1000);
        else Thread.Sleep((int)Math.Ceiling((qpcDeadline - now) * 1000.0 / Stopwatch.Frequency));
    }
}
