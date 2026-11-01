using System;
using System.Threading;
using PX86.N64Emulator.HWController;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    // Every N64 diagnostic lives here; call sites are marked // DIAG, so deleting this file
    // (and those lines) removes them all.
    //
    // [HANG] locator: the emulation loop stores the phase it is in (one store per phase)
    // and counts its iterations; a watchdog thread reports, once per stall, any iteration
    // that has not finished within a second: the phase and the machine's state.
    internal static unsafe class Diagnostics
    {
        internal const int PhaseCpu = 0, PhaseRsp = 1, PhaseRdp = 2, PhasePi = 3, PhaseSi = 4,
            PhaseVi = 5, PhaseAi = 6, PhasePresent = 7, PhasePacing = 8, PhaseCommands = 9;
        private static readonly string[] PhaseNames =
            { "cpu (RunX86Chain)", "rsp (RSP chain / RDP decode loop)", "rdp (ExecuteRDP)", "pi", "si", "vi",
              "ai", "present", "pacing (frame limiter)", "commands" };

        internal static volatile int Phase;
        internal static long Iterations;

        private static Thread? watchdog;
        private static volatile bool running;
        private static CPU? cpu;
        private static Bus? bus;

        internal static void StartHangLocator(CPU vr4300, Bus machine)
        {
            cpu = vr4300;
            bus = machine;
            if (watchdog != null)
                return;
            running = true;
            watchdog = new Thread(Watch) { IsBackground = true, Name = "N64 hang locator", Priority = ThreadPriority.BelowNormal };
            watchdog.Start();
        }

        internal static void StopHangLocator()
        {
            running = false;
            watchdog = null;
        }

        private static void Watch()
        {
            long seen = -1;
            long stuckSince = 0;
            bool reported = false;
            while (running)
            {
                Thread.Sleep(250);
                long now = Environment.TickCount64;
                long iterations = Interlocked.Read(ref Iterations);
                if (iterations != seen)
                {
                    seen = iterations;
                    stuckSince = now;
                    reported = false;
                    continue;
                }
                if (reported || now - stuckSince < 1000 || cpu == null || bus == null)
                    continue;
                reported = true;
                int phase = Phase;
                string name = (uint)phase < (uint)PhaseNames.Length ? PhaseNames[phase] : phase.ToString();
                SP sp = bus.sp;
                DPC dpc = bus.dpc;
                uint[] vi = bus.vi.Registers;
                Console.WriteLine($"[HANG] emulation loop inside {name} for {now - stuckSince} ms: " +
                    $"VR4300 PC 0x{cpu.runState->GlobalIndex << 2:X16}; " +
                    $"SP status 0x{sp.State->Status:X} PC 0x{sp.State->PC:X3}; " +
                    $"DPC start 0x{dpc.Start:X} current 0x{dpc.Current:X} end 0x{dpc.End:X} status 0x{dpc.Status:X} pending {dpc.SubmissionPending} ops {dpc.OperationCount}; " +
                    $"VI origin 0x{vi[VI.Origin]:X} width {vi[VI.Width]} control 0x{vi[VI.Control]:X} frames {bus.vi.Frames}; " +
                    $"MI pending 0x{bus.mi.Pending:X}; AI rate {bus.ai.SampleRate()}");
            }
        }
    }
}
