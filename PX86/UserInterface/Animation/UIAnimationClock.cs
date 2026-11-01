using System;
using System.Diagnostics;

namespace PX86
{
    /// <summary>Real-time animation clock; never depends on emulated cycles or GS presents.</summary>
    public sealed class UIAnimationClock
    {
        private long startTicks;
        private long lastTicks;

        public void Start()
        {
            startTicks = Stopwatch.GetTimestamp();
            lastTicks = startTicks;
        }

        public void Advance(out double elapsedSeconds, out double deltaSeconds)
        {
            long now = Stopwatch.GetTimestamp();
            elapsedSeconds = (now - startTicks) / (double)Stopwatch.Frequency;
            deltaSeconds = Math.Clamp((now - lastTicks) / (double)Stopwatch.Frequency, 0.0, 0.1);
            lastTicks = now;
        }
    }
}
