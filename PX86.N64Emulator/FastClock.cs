using System.Diagnostics;
using System.Threading;

namespace PX86.N64Emulator
{
    // The emulation loop times each of its phases on every iteration when the metrics
    // window is shown: many clock reads a second. Stopwatch goes through
    // QueryPerformanceCounter (ntdll, RDTSCP plus scaling); this is the raw time-stamp
    // counter through a four-instruction leaf, called without a GC transition, in ticks
    // of Frequency (calibrated against Stopwatch once). The PS2's FastClock.
    internal static unsafe class FastClock
    {
        private static readonly delegate* unmanaged[SuppressGCTransition]<long> readTsc;
        internal static readonly long Frequency;

        static FastClock()
        {
            var x = new JITx86_VR4300.X64Emitter();
            x.U8(0x0F); x.U8(0x31);                         // rdtsc
            x.U8(0x48); x.U8(0xC1); x.U8(0xE2); x.U8(0x20); // shl rdx, 32
            x.U8(0x48); x.U8(0x09); x.U8(0xD0);             // or rax, rdx
            x.Ret();
            byte[] unwind = x.GetWindowsUnwindBuffer(out int unwindLength);
            readTsc = (delegate* unmanaged[SuppressGCTransition]<long>)
                JITx86_VR4300.JITx86ExecutableMemory.Allocate(x.Code.Buffer, x.Code.Count, unwind, unwindLength);
            if (readTsc == null)
            {
                Frequency = Stopwatch.Frequency;
                return;
            }

            // Calibrate over ~20 ms; an invariant TSC holds this rate from then on.
            long s0 = Stopwatch.GetTimestamp(), t0 = readTsc();
            while (Stopwatch.GetTimestamp() - s0 < Stopwatch.Frequency / 50) Thread.SpinWait(16);
            long s1 = Stopwatch.GetTimestamp(), t1 = readTsc();
            long ticks = t1 - t0, elapsed = s1 - s0;
            Frequency = ticks > 0 && elapsed > 0
                ? (long)(ticks * (double)Stopwatch.Frequency / elapsed)
                : 0;
            if (Frequency <= 0)
            {
                readTsc = null;
                Frequency = Stopwatch.Frequency;
            }
        }

        internal static long Now() => readTsc != null ? readTsc() : Stopwatch.GetTimestamp();
    }
}
