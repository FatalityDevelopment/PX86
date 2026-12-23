using PX86;
using System;
using System.Diagnostics;
using System.Threading;
using PX86.PS2Emulator.EE;

namespace PX86.PS2Emulator
{
    // The emulation loop times each of its phases on every slice, roughly ten reads per
    // slice and a slice every 2048 EE cycles: over a million clock reads a second.
    // Stopwatch goes through QueryPerformanceCounter (ntdll, RDTSCP plus scaling);
    // this is the raw time-stamp counter through a four-instruction leaf, called without
    // a GC transition, in ticks of Frequency (calibrated against Stopwatch once).
    internal static unsafe class FastClock
    {
        private static readonly delegate* unmanaged[SuppressGCTransition]<long> readTsc;
        internal static readonly long Frequency;

        static FastClock()
        {
            try
            {
                var x = new JITx86.X64Emitter();
                x.U8(0x0F); x.U8(0x31);              // rdtsc
                x.U8(0x48); x.U8(0xC1); x.U8(0xE2); x.U8(0x20); // shl rdx, 32
                x.U8(0x48); x.U8(0x09); x.U8(0xD0);  // or rax, rdx
                x.Ret();
                readTsc = (delegate* unmanaged[SuppressGCTransition]<long>)
                    JITx86.JITx86ExecutableMemory.Allocate(x.Code.ToArray(), x.BuildWindowsUnwindInfo());
            }
            catch (Exception)
            {
                readTsc = null;
            }
            if (readTsc == null)
            {
                Frequency = Stopwatch.Frequency;
                return;
            }

            // Calibrate over ~20 ms; an invariant TSC holds this rate from then on.
            long s0 = Stopwatch.GetTimestamp(), t0 = readTsc();
            while (Stopwatch.GetTimestamp() - s0 < Stopwatch.Frequency / 50)
                Thread.SpinWait(20);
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
