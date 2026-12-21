using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator;

// Frame-limiter waits without burning a core: a high-resolution waitable
// timer sleeps in short chunks until about 1 ms before the pacing target;
// the caller spins the rest. Host pacing only, never guest time.
public sealed unsafe partial class Program
{
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int SetWaitableTimer(nint timer, long* dueTime, int period, nint completion, nint argument, int resume);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    private const uint CreateWaitableTimerHighResolution = 0x2, TimerAllAccess = 0x1F0003;
    private nint pacingTimer;
    private bool pacingTimerUnavailable;

    // True if it slept; false when the remaining time is short (spin) or no
    // high-resolution timer exists on this system.
    private bool PacingSleep(long remainingTicks)
    {
        long guard = Stopwatch.Frequency / 1000; // last millisecond is spun
        if (remainingTicks <= guard || pacingTimerUnavailable) return false;
        if (pacingTimer == 0)
        {
            pacingTimer = OperatingSystem.IsWindows() ? CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess) : 0;
            if (pacingTimer == 0) { pacingTimerUnavailable = true; return false; }
        }
        // At most 2 ms per wait, so commands are still seen promptly.
        long sleep = Math.Min(remainingTicks - guard, Stopwatch.Frequency / 500);
        long due = -(sleep * 10_000_000 / Stopwatch.Frequency); // relative, 100 ns units
        if (due >= 0 || SetWaitableTimer(pacingTimer, &due, 0, 0, 0, 0) == 0) return false;
        WaitForSingleObject(pacingTimer, 10);
        return true;
    }
}
