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
        internal const int PhaseCpu = 0, PhaseRsp = 1, PhaseRdp = 2,
            PhaseVi = 3, PhaseAi = 4, PhasePresent = 5, PhasePacing = 6, PhaseCommands = 7;
        private static readonly string[] PhaseNames =
            { "cpu (RunX86Chain)", "rsp (RSP chain / RDP decode loop)", "rdp (ExecuteRDP)", "vi",
              "ai", "present", "pacing (frame limiter)", "commands" };

        internal static volatile int Phase;
        internal static long Iterations;

        // The metrics overlay, logged each window to dumps/n64_metrics.txt (the last 120
        // windows), so a slow scene can be read after the fact. Only while the overlay is on.
        private static readonly System.Collections.Generic.Queue<string> metricWindows = new();
        private static readonly object logLock = new();
        private static string[]? pendingWindows;
        private static bool writingMetrics;
        // Exits from compiled VR4300 code per metrics window (emulation thread only).
        private static long lastCompileTicks;
        internal static long CountTlbInvalidate, TlbInvalidateTicks, CountTlbOp, CountTlbRefresh, TlbRefreshTicks;
        internal static long CountBatches, CountSegments, CountOps, CountLoadSegments, FrozenBytes, FrozenRegions, FreezeTicks, FreezeFailed;
        internal static long CountLoad, CountStore, CountLoadKuseg, CountStoreKuseg, CountHardware,
            CountSelect, CountRecompile, CountSync, CountSyncRun;
        // DIAG: PX86_N64_GPUPROF=1 times every RDP batch's dispatches (not 1 in 32);
        // each metrics window lists its slowest sampled dispatches with their segments.
        internal static readonly bool GpuProfileAll = Environment.GetEnvironmentVariable("PX86_N64_GPUPROF") == "1";
        private static readonly System.Collections.Generic.List<(double Ns, byte Kind, string? Info)> slowDispatches = new();
        private static double dispatchNsTotal;
        private static long dispatchCount;
        internal static void NoteDispatch(double ns, byte kind, string? info)
        {
            dispatchNsTotal += ns;
            dispatchCount++;
            slowDispatches.Add((ns, kind, info));
            if (slowDispatches.Count > 64)
            {
                slowDispatches.Sort((a, b) => b.Ns.CompareTo(a.Ns));
                slowDispatches.RemoveRange(16, slowDispatches.Count - 16);
            }
        }
        // DIAG: fence-wait time by caller: 1 deferred sync past its bound, 2 a new full sync
        // finishing the previous one, 3 synchronous full sync, 4 batch that could not freeze its
        // inputs, 5 Present.
        private static readonly long[] fenceTicks = new long[6];
        private static readonly long[] fenceCounts = new long[6];
        internal static void NoteFence(int site, long ticks)
        {
            fenceTicks[site] += ticks;
            fenceCounts[site]++;
        }
        internal static void LogMetrics(string text)
        {
            {
                var fb = new System.Text.StringBuilder(Environment.NewLine + "FENCE by site:");
                for (int i = 0; i < 6; i++)
                {
                    fb.Append($"  {i}: {fenceCounts[i]} / {fenceTicks[i] * 1000.0 / FastClock.Frequency:0.0} ms");
                    fenceTicks[i] = 0;
                    fenceCounts[i] = 0;
                }
                text += fb.ToString();
            }
            if (dispatchCount != 0)
            {
                slowDispatches.Sort((a, b) => b.Ns.CompareTo(a.Ns));
                var sb = new System.Text.StringBuilder();
                sb.Append(Environment.NewLine).Append($"GPU dispatches sampled {dispatchCount:N0}, {dispatchNsTotal / 1e6:0.0} ms; slowest:");
                for (int i = 0; i < Math.Min(10, slowDispatches.Count); i++)
                {
                    var d = slowDispatches[i];
                    string kind = d.Kind switch { 1 => "load", 2 => "enhanced", 3 => "native", 4 => "fill", _ => "kind" + d.Kind };
                    sb.Append(Environment.NewLine).Append($"  {d.Ns / 1e6,7:0.000} ms {kind,-8} {d.Info}");
                }
                text += sb.ToString();
                slowDispatches.Clear();
                dispatchNsTotal = 0;
                dispatchCount = 0;
            }
            text += Environment.NewLine +
                $"EXITS load {CountLoad:N0} (kuseg {CountLoadKuseg:N0})  store {CountStore:N0} (kuseg {CountStoreKuseg:N0})  hw {CountHardware:N0}" +
                Environment.NewLine +
                $"      select {CountSelect:N0}  recompile {CountRecompile:N0} ({(JITx86_VR4300.CompileTicks - lastCompileTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} ms)  sync {CountSync:N0} (ran {CountSyncRun:N0})" + Environment.NewLine +
                $"      tlb invalidate {CountTlbInvalidate:N0} ({TlbInvalidateTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} ms)  refresh {CountTlbRefresh:N0} ({TlbRefreshTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} ms)  tlb ops {CountTlbOp:N0}" + Environment.NewLine +
                $"      rdp batches {CountBatches:N0}  segments {CountSegments:N0} (with loads {CountLoadSegments:N0})  ops {CountOps:N0}  verify {Memory.TLB.VerifyChecks:N0} mismatches {Memory.TLB.VerifyMismatches:N0}" + Environment.NewLine +
                $"      frozen {FrozenBytes / 1048576.0:0.0} MB in {FrozenRegions:N0} regions ({FreezeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.0} ms, {FreezeFailed} too large)";
            CountBatches = CountSegments = CountOps = CountLoadSegments = FrozenBytes = FrozenRegions = FreezeTicks = FreezeFailed = 0;
            CountTlbInvalidate = TlbInvalidateTicks = CountTlbOp = CountTlbRefresh = TlbRefreshTicks = 0;
            CountLoad = CountStore = CountLoadKuseg = CountStoreKuseg = CountHardware = 0;
            CountSelect = CountRecompile = CountSync = CountSyncRun = 0;
            lastCompileTicks = JITx86_VR4300.CompileTicks;
            metricWindows.Enqueue("==== " + DateTime.Now.ToString("HH:mm:ss") + Environment.NewLine + text);
            if (metricWindows.Count > 120)
                metricWindows.Dequeue();
            // Each snapshot contains the whole rolling log. Keep only the newest
            // pending one if a file write stalls. No renderer state leaves this thread.
            lock (logLock)
            {
                pendingWindows = metricWindows.ToArray();
                if (writingMetrics) return;
                writingMetrics = ThreadPool.QueueUserWorkItem(static _ => WriteMetrics());
            }
        }

        private static void WriteMetrics()
        {
            while (true)
            {
                string[] windows;
                lock (logLock)
                {
                    if (pendingWindows == null)
                    {
                        writingMetrics = false;
                        return;
                    }
                    windows = pendingWindows;
                    pendingWindows = null;
                }
                try
                {
                    string root = Path.GetFullPath("dumps");
                    Directory.CreateDirectory(root);
                    File.WriteAllText(Path.Combine(root, "n64_metrics.txt"), string.Join(Environment.NewLine, windows));
                }
                catch (IOException) { } // Diagnostics must not interrupt gameplay.
                catch (UnauthorizedAccessException) { }
            }
        }

        private static Thread? watchdog;
        private static volatile bool running;
        private static CPU? cpu;
        private static Bus? bus;

        internal static void StartHangLocator(CPU vr4300, Bus machine)
        {
            cpu = vr4300;
            bus = machine;
            // Opt-in (PX86_N64_HANGLOG=1): a passive observer that only prints where the
            // loop is stuck; no extra thread runs during normal play.
            if (watchdog != null || Environment.GetEnvironmentVariable("PX86_N64_HANGLOG") != "1")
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
                long iterations = Volatile.Read(ref Iterations);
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
