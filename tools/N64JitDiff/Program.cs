using System.Collections.Generic;
using System.Diagnostics;
using PX86.N64Emulator;
using PX86.N64Emulator.HWController;
using PX86.N64Emulator.Memory;

// Lockstep differential for the VR4300 recompiler.
//
//   N64JitDiff <rom.z64> [warmup iterations] [span iterations] [engine]
//
// Boots the cartridge as Program.Start does, runs `warmup` iterations of the main loop's
// schedule on the interpreter, snapshots the machine, then runs `span` iterations twice from
// the snapshot: reference = interpreter, candidate = `engine` (interp | jit). The state hash
// after every iteration must agree; the first iteration that differs is reported with the
// registers that differ. The RDP is reduced to its CPU-visible effects (DPC prepare/complete
// and the DP interrupt) -- the same in both runs.
unsafe class Program
{
    const int CPUCycleLimit = 2040;
    const long CPUClockHz = 93750000;

    static Bus bus;
    static ulong chainBase;
    static int rspMode, rspReplay;
    static bool rspFresh;
    static Dictionary<string, ulong> firstPass;
    static readonly List<int> rspCounts = new();
    static readonly List<int> rspRunsAfter = new();
    static long candidateCpuTicks, referenceCpuTicks, rspTicks, rspInstructions, hardwareTicks;
    static CPU cpu;
    static long rspCyclesPending;
    // rdpcap: 1 = waiting for a full sync, 2 = recording, 3 = done.
    static int captureState, captureTarget;
    static readonly List<byte[]> captureOps = new();
    static readonly List<int> captureFrames = new();
    static int captureCount;
    static byte[] captureRam;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern IntPtr AddVectoredExceptionHandler(uint first, IntPtr handler);

    // An access violation in native code: name the faulting instruction and registers.
    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    static int OnException(IntPtr pointers)
    {
        uint* record = *(uint**)pointers;
        byte* context = *(byte**)((byte*)pointers + 8);
        if (record[0] != 0xC0000005u)
            return 0;
        string[] names = { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15" };
        ulong rip = *(ulong*)(context + 0xF8);
        Console.Error.WriteLine($"ACCESS VIOLATION at rip 0x{rip:X16} (chain +0x{(long)(rip - chainBase):X}), {(((ulong*)record)[4] == 0 ? "read" : "write")} 0x{((ulong*)record)[5]:X16}");
        for (int i = 0; i < 16; i++)
            Console.Error.WriteLine($"  {names[i]} = 0x{*(ulong*)(context + 0x78 + i * 8):X16}");
        byte[] around = new byte[320];
        System.Runtime.InteropServices.Marshal.Copy((IntPtr)(long)(rip - 256), around, 0, around.Length);
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "n64jitdiff_fault_code.bin"), around);
        return 0;
    }

    static int Main(string[] args)
    {
        AddVectoredExceptionHandler(1, (IntPtr)(delegate* unmanaged<IntPtr, int>)&OnException);
        if (args.Length > 0 && args[0] == "clock")
        {
            Type clock = typeof(CPU).Assembly.GetType("PX86.N64Emulator.FastClock")!;
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            long frequency = (long)clock.GetField("Frequency", flags)!.GetValue(null)!;
            var now = clock.GetMethod("Now", flags)!;
            long f0 = (long)now.Invoke(null, null)!, s0 = Stopwatch.GetTimestamp();
            Thread.Sleep(1000);
            long f1 = (long)now.Invoke(null, null)!, s1 = Stopwatch.GetTimestamp();
            double fastMs = (f1 - f0) * 1000.0 / frequency, stopMs = (s1 - s0) * 1000.0 / Stopwatch.Frequency;
            Console.WriteLine($"FastClock.Frequency {frequency}; 1 s by Stopwatch = {stopMs:0.0} ms, by FastClock = {fastMs:0.0} ms");
            return 0;
        }
        // N64JitDiff emitters: the VR4300 opcodes the active native table has no emitter for.
        if (args.Length > 0 && args[0] == "emitters")
        {
            var set = X86InstructionDispatch.ActiveInstructionSet;
            foreach (var opField in typeof(PX86.VR4300.OpIndexes).GetFields())
                if (opField.IsLiteral && opField.FieldType == typeof(int) && !set.HasEmitter((int)opField.GetValue(null)!))
                    Console.WriteLine($"  {opField.Name} ({opField.GetValue(null)})");
            return 0;
        }
        if (args.Length > 0 && args[0] == "conv")
        {
            double[] probes = { 1e10, -1e10, double.NaN, 2147483647.0, 2147483648.0, -2147483649.0, 1e30, -1e30, double.PositiveInfinity, double.NegativeInfinity };
            foreach (double d in probes)
                Console.WriteLine($"{d}: int {unchecked((int)d)} long {unchecked((long)d)} float->int {unchecked((int)(float)d)}");
            return 0;
        }
        if (args.Length == 0)
        {
            Console.WriteLine("usage: N64JitDiff <rom> [warmup] [span] [engine] [trace]");
            return 1;
        }
        string rom = args[0];
        int warmup = args.Length > 1 ? int.Parse(args[1]) : 20000;
        int span = args.Length > 2 ? int.Parse(args[2]) : 20000;
        string engine = args.Length > 3 ? args[3] : "interp";
        bool traceIterations = args.Length > 4 && args[4] == "trace";

        var initClock = Stopwatch.StartNew();
        bus = new Bus();
        Console.WriteLine($"init: Bus {initClock.ElapsedMilliseconds} ms");
        cpu = new CPU(bus);
        Console.WriteLine($"init: CPU {initClock.ElapsedMilliseconds} ms");
        cpu.Init();
        Console.WriteLine($"init: CPU.Init {initClock.ElapsedMilliseconds} ms");
        if (bus.cartridge.Load(rom, Cartridge.SaveKind.None) < 0)
        {
            Console.WriteLine("cartridge load failed: " + bus.cartridge.Error);
            return 2;
        }
        bus.vi.VideoClock = bus.cartridge.Region switch
        {
            (byte)'D' or (byte)'F' or (byte)'I' or (byte)'P' or (byte)'S' or (byte)'U' or (byte)'X' or (byte)'Y' => 49656530,
            (byte)'B' => 48628316,
            _ => 48681812
        };
        bus.Reset();
        Console.WriteLine($"init: cartridge+reset {initClock.ElapsedMilliseconds} ms");
        if (cpu.BootCartridge() < 0)
        {
            Console.WriteLine("IPL3 boot failed");
            return 2;
        }
        Console.WriteLine($"init: boot {initClock.ElapsedMilliseconds} ms");
        Console.WriteLine($"{Path.GetFileName(rom)}: warmup {warmup}, span {span}, candidate {engine}");
        chainBase = (ulong)(long)(IntPtr)typeof(JITx86_VR4300).GetField("_vrChainCode",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        if (args.Length > 5 && args[4] == "chain")
        {
            byte[] chainBytes = new byte[2048];
            System.Runtime.InteropServices.Marshal.Copy((IntPtr)(long)chainBase, chainBytes, 0, chainBytes.Length);
            File.WriteAllBytes(args[5], chainBytes);
        }
        if (engine == "jit" && cpu.RunX86Chain == null)
        {
            Console.WriteLine("the recompiler's chain is not built");
            return 2;
        }

        // state=<emulator savestate .sav>: start from that state (TMEM and the coverage
        // buffer are GPU state the capture rebuilds; they are not restored).
        string statePath = args.FirstOrDefault(a => a.StartsWith("state=", StringComparison.Ordinal));
        if (statePath != null && LoadSavestate(statePath.Substring(6)) < 0)
            return 2;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < warmup; i++)
            if (Iterate(false) < 0) { Console.WriteLine($"warmup failed at {i}: {cpu.LastError}"); return 2; }
        Console.WriteLine($"warmup: {sw.ElapsedMilliseconds} ms, PC 0x{cpu.runState->GlobalIndex << 2:X16}, VI frames {bus.vi.Frames}");

        // N64JitDiff <rom> <warmup> <count> dis <physical hex>: the RDRAM code there.
        if (engine == "dis")
        {
            uint at = Convert.ToUInt32(args[4], 16) & ~3u;
            for (int i = 0; i < span; i++)
            {
                uint word = RAM.RDRAM[(int)(at >> 2) + i];
                Console.WriteLine($"  {0x80000000u | (at + (uint)i * 4):X8}: {word:X8}  {PX86.VR4300.Disassemble(word)}");
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <bytes> block <virtual hex> <out.bin>: compile the block
        // there (no execution) and write its native code, for an offline disassembler.
        if (engine == "block")
        {
            ulong at = Convert.ToUInt64(args[4], 16);
            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            Type jitType = typeof(JITx86_VR4300);
            nint link = (nint)(IntPtr)jitType.GetField("_vrChainLinkPtr", flags)!.GetValue(null)!;
            nint normal = (nint)(IntPtr)jitType.GetField("_vrNormalChainLinkPtr", flags)!.GetValue(null)!;
            nint branch = (nint)(IntPtr)jitType.GetField("_vrStaticBranchChainLinkPtr", flags)!.GetValue(null)!;
            IntPtr mem = JITx86_VR4300.RecompileChain(cpu, at >> 2, JITx86_VR4300.DefaultLinearScanLimit,
                X86InstructionDispatch.ActiveInstructionSet, link, normal, branch);
            if (mem == IntPtr.Zero)
            {
                Console.WriteLine($"not compiled; stopped at window index {JITx86_VR4300.LastCompileFailure}");
                return 1;
            }
            byte[] code = new byte[span];
            System.Runtime.InteropServices.Marshal.Copy(mem, code, 0, span);
            File.WriteAllBytes(args[5], code);
            Console.WriteLine($"block 0x{at:X16} at 0x{(long)mem:X16}; links: chain 0x{(long)link:X} normal 0x{(long)normal:X}; " +
                $"check 0x{(long)JITx86_VR4300.InterruptCheckPtr:X} interrupt 0x{(long)JITx86_VR4300.InterruptLinkPtr:X}");
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frames> sweep: run <vi frames> on the recompiler (A/Start
        // pulses), then compile every function start (after a jr ra pair) and JAL target in
        // RDRAM and report each block the builder refuses, with the code around the stop.
        if (engine == "sweep")
        {
            ulong startFrame = bus.vi.Frames;
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                ulong viNow = bus.vi.Frames;
                bool press = viNow >= 360 && (viNow % 60) < 5;
                bus.pif.controller.SetState(press ? (ushort)(Controller.A | Controller.Start) : (ushort)0, 0, 0);
                if (Iterate(true) < 0) { Console.WriteLine($"run failed: {cpu.LastError}"); return 2; }
            }
            var sweepFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            Type sweepJit = typeof(JITx86_VR4300);
            nint sweepLink = (nint)(IntPtr)sweepJit.GetField("_vrChainLinkPtr", sweepFlags)!.GetValue(null)!;
            nint sweepNormal = (nint)(IntPtr)sweepJit.GetField("_vrNormalChainLinkPtr", sweepFlags)!.GetValue(null)!;
            nint sweepBranch = (nint)(IntPtr)sweepJit.GetField("_vrStaticBranchChainLinkPtr", sweepFlags)!.GetValue(null)!;
            int words = (int)(RAM.RDRAMSize / 4);
            var heads = new SortedSet<int>();
            for (int i = 0x400 / 4; i + 2 < words; i++)
            {
                uint w = RAM.RDRAM[i];
                if (w == 0x03E00008u) heads.Add(i + 2);
                if ((w >> 26) == 3) { int t = (int)((w & 0x03FFFFFFu) & (uint)(words - 1)); if (t >= 0x100) heads.Add(t); }
            }
            int failures = 0, tried = 0;
            var seenStops = new HashSet<ulong>();
            foreach (int head in heads)
            {
                ulong at = 0xFFFFFFFF80000000UL | ((ulong)(uint)head << 2);
                tried++;
                JITx86_VR4300.LastCompileFailure = -1;
                IntPtr mem = JITx86_VR4300.RecompileChain(cpu, at >> 2, JITx86_VR4300.DefaultLinearScanLimit,
                    X86InstructionDispatch.ActiveInstructionSet, sweepLink, sweepNormal, sweepBranch);
                if (mem != IntPtr.Zero || JITx86_VR4300.LastCompileFailure < 0)
                    continue;
                ulong stop = unchecked(JITx86_VR4300.LastCompileFailureBase + (ulong)(long)JITx86_VR4300.LastCompileFailure) << 2;
                failures++;
                if (!seenStops.Add(stop) || seenStops.Count > 12)
                    continue;
                Console.WriteLine($"block 0x{at:X16} refused at 0x{stop:X16}:");
                {
                    var sf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
                    object view = typeof(JITx86_VR4300).GetMethod("SelectWindow", sf)!.Invoke(null, new object[] { at >> 2 })!;
                    var cacheView = (JITx86_VR4300.ICacheView)view;
                    int local = (int)cacheView.IndexOf(at >> 2);
                    var shape = JITx86_VR4300.X86BlockScanner.Build(cacheView, local, JITx86_VR4300.DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet, false);
                    int stopLocal = (int)((long)(stop >> 2) - (long)cacheView.BaseIndex);
                    var ordered = shape.OrderedIndices;
                    int at0 = Array.IndexOf(ordered, stopLocal);
                    Console.Write("    ordered near stop:");
                    for (int k = Math.Max(0, at0 - 8); k < Math.Min(ordered.Length, at0 + 6); k++)
                    {
                        int o = ordered[k];
                        Console.Write($" {0x80000000u | (uint)((cacheView.BaseIndex + (ulong)o) << 2) & 0x80FFFFFFu:X8}" +
                            (shape.IsInlineBranch(o) ? "[B]" : "") + (shape.IsElidedAlwaysTakenBranch(o) ? "[E]" : "") +
                            (shape.TryGetForcedNext(o, out int fn) ? $"[->{0x80000000u | (uint)((cacheView.BaseIndex + (ulong)fn) << 2) & 0x80FFFFFFu:X8}]" : ""));
                    }
                    Console.WriteLine($" (stop at ordered[{at0}])");
                }
                int stopWord = (int)((stop & 0x7FFFFF) >> 2);
                for (int k = Math.Max(head, stopWord - 6); k <= stopWord + 3 && k < words; k++)
                    Console.WriteLine($"  {(k == stopWord ? ">" : " ")} {0x80000000u | (uint)(k * 4):X8}: {RAM.RDRAM[k]:X8}  {PX86.VR4300.Disassemble(RAM.RDRAM[k])}");
            }
            Console.WriteLine($"swept {tried} heads, {failures} refused, {seenStops.Count} distinct stops");
            return 0;
        }

        // N64JitDiff <rom> <warmup> <frames> rdpcap <out.bin>: the RDP operations of the next
        // <frames> full-sync batches after warmup, with RDRAM where they start, for
        // tools/N64RdpDiff (old per-operation RDP shaders against the tiled passes).
        // N64JitDiff <rom> <warmup> <vi frames> timing: per 60 VI frames, wall time in the
        // VR4300, the RSP and the rest, instructions, compiles (both recompilers).
        if (engine == "timing")
        {
            rspMode = 1;
            ulong startFrame = bus.vi.Frames, mark = bus.vi.Frames;
            long lastBlocks = JITx86_VR4300.CompiledBlocks, lastRspBlocks = JITx86_RSP.CompiledBlocks;
            long cpuTicks = 0, hwTicks = 0, cpuInsns = 0, rspInsnsStart = rspInstructions, rspTicksStart = rspTicks;
            long windowStart = Stopwatch.GetTimestamp();
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                long t0 = Stopwatch.GetTimestamp();
                long ran = cpu.RunX86Chain(CPUCycleLimit);
                long t1 = Stopwatch.GetTimestamp();
                if (ran <= 0 || Hardware(ran) < 0) { Console.WriteLine($"run failed: {cpu.LastError}"); return 2; }
                long t2 = Stopwatch.GetTimestamp();
                cpuTicks += t1 - t0; hwTicks += t2 - t1; cpuInsns += ran;
                if (rspCounts.Count > 100000) rspCounts.Clear();
                if (bus.vi.Frames - mark < 60) continue;
                mark = bus.vi.Frames;
                double msTick = Stopwatch.Frequency / 1000.0;
                long rspT = rspTicks - rspTicksStart, rspI = rspInstructions - rspInsnsStart;
                double wall = (Stopwatch.GetTimestamp() - windowStart) / msTick;
                Console.WriteLine($"VI {bus.vi.Frames,5}: wall {wall,6:0} ms ({60000.0 / wall,5:0} VBS) | cpu {cpuTicks / msTick,5:0} ms {cpuInsns / 1e6,6:0.0}M | rsp {rspT / msTick,5:0} ms {rspI / 1e6,6:0.0}M | other {(hwTicks - rspT) / msTick,5:0} ms | compiles {JITx86_VR4300.CompiledBlocks - lastBlocks,5} / rsp {JITx86_RSP.CompiledBlocks - lastRspBlocks}");
                lastBlocks = JITx86_VR4300.CompiledBlocks; lastRspBlocks = JITx86_RSP.CompiledBlocks;
                cpuTicks = hwTicks = cpuInsns = 0; rspInsnsStart = rspInstructions; rspTicksStart = rspTicks;
                windowStart = Stopwatch.GetTimestamp();
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frame> viregs: the VI registers at each of 6
        // retraces from that frame.
        if (engine == "viregs")
        {
            while (bus.vi.Frames < (ulong)span)
                if (Iterate(true) < 0) { Console.WriteLine("run failed"); return 2; }
            for (int n = 0; n < 6; n++)
            {
                ulong f0 = bus.vi.Frames;
                while (bus.vi.Frames == f0)
                    if (Iterate(true) < 0) { Console.WriteLine("run failed"); return 2; }
                uint[] r = bus.vi.Registers;
                Console.WriteLine($"VI {bus.vi.Frames}: " + string.Join(" ", Enumerable.Range(0, 14).Select(i => $"r{i}=0x{r[i]:X}")));
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frames> rdpstats: per 60 VI frames, RDP operations,
        // full syncs, and the segments RDPSegments.Build makes of them (GPU passes).
        if (engine == "rdpstats")
        {
            statsMode = true;
            ulong startFrame = bus.vi.Frames, mark = bus.vi.Frames;
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                if (Iterate(true) < 0) { Console.WriteLine($"run failed: {cpu.LastError}"); return 2; }
                if (bus.vi.Frames - mark < 60) continue;
                mark = bus.vi.Frames;
                Console.WriteLine($"VI {bus.vi.Frames,5}: {statsOps,7} ops, {statsSyncs,3} full syncs, {statsSegments,6} segments (max {statsMaxSegments} in one batch), {statsTiles,9} tile groups");
                statsOps = statsSyncs = statsSegments = statsTiles = statsMaxSegments = 0;
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frames> airate: the AI sample rate's changes.
        if (engine == "airate")
        {
            ulong startFrame = bus.vi.Frames, mark = bus.vi.Frames;
            int rate = bus.ai.SampleRate(), changes = 0;
            var seen = new SortedDictionary<int, int>();
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                if (Iterate(true) < 0) { Console.WriteLine($"run failed: {cpu.LastError}"); return 2; }
                if (bus.ai.SampleRate() != rate)
                {
                    rate = bus.ai.SampleRate();
                    changes++;
                    seen[rate] = seen.GetValueOrDefault(rate) + 1;
                }
                if (bus.vi.Frames - mark < 300) continue;
                mark = bus.vi.Frames;
                Console.WriteLine($"VI {bus.vi.Frames,5}: {changes} rate changes so far; rates seen: {string.Join(", ", seen.Select(kv => $"{kv.Key} x{kv.Value}"))}");
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frames> compiles: blocks compiled per 60 VI frames.
        if (engine == "compiles" || engine == "compiles-idle")
        {
            bool idle = engine == "compiles-idle";
            ulong startFrame = bus.vi.Frames, mark = bus.vi.Frames;
            long lastBlocks = JITx86_VR4300.CompiledBlocks;
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                ulong viNow = bus.vi.Frames;
                bool press = !idle && viNow >= 360 && (viNow % 60) < 5;
                bus.pif.controller.SetState(press ? (ushort)(Controller.A | Controller.Start) : (ushort)0, 0, 0);
                if (Iterate(true) < 0) { Console.WriteLine($"run failed: {cpu.LastError}"); return 2; }
                if (bus.vi.Frames - mark < 60) continue;
                mark = bus.vi.Frames;
                int regions = (int)typeof(JITx86_VR4300.JITx86ExecutableMemory).GetField("regionCount",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
                int places = (int)typeof(JITx86_VR4300.JITx86ExecutableMemory).GetField("pooledCount",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
                Console.WriteLine($"VI {bus.vi.Frames}: +{JITx86_VR4300.CompiledBlocks - lastBlocks} blocks (total {JITx86_VR4300.CompiledBlocks}), places {places}, region records {regions}");
                lastBlocks = JITx86_VR4300.CompiledBlocks;
            }
            return 0;
        }

        // N64JitDiff <rom> <warmup> <vi frames> swaps: how many VI retraces each displayed
        // frame stays up (VI origin changes per retrace), as the game itself paces them.
        if (engine == "swaps")
        {
            var histogram = new SortedDictionary<int, int>();
            ulong startFrame = bus.vi.Frames, lastSwapFrame = bus.vi.Frames;
            uint origin = bus.vi.Registers[VI.Origin];
            int swaps = 0, windowSwaps = 0;
            ulong windowStart = bus.vi.Frames;
            while (bus.vi.Frames - startFrame < (ulong)span)
            {
                if (Iterate(true) < 0) { Console.WriteLine("run failed"); return 2; }
                if (bus.vi.Registers[VI.Origin] == origin) continue;
                origin = bus.vi.Registers[VI.Origin];
                int held = (int)(bus.vi.Frames - lastSwapFrame);
                lastSwapFrame = bus.vi.Frames;
                histogram[held] = histogram.GetValueOrDefault(held) + 1;
                swaps++;
                windowSwaps++;
                if (bus.vi.Frames - windowStart >= 300)
                {
                    Console.WriteLine($"  VI {windowStart,5}-{bus.vi.Frames,5}: {windowSwaps * 60.0 / (bus.vi.Frames - windowStart):0.0} game fps");
                    windowStart = bus.vi.Frames;
                    windowSwaps = 0;
                }
            }
            ulong vis = bus.vi.Frames - startFrame;
            Console.WriteLine($"{vis} VI retraces, {swaps} framebuffer swaps: {swaps * 60.0 / vis:0.0} game fps at 60 VI/s");
            foreach (var kv in histogram) Console.WriteLine($"  held {kv.Key} retraces: {kv.Value} frames");
            return 0;
        }

        if (engine == "rdpcap" || engine == "rdpcap-interp")
        {
            captureInterpreter = engine == "rdpcap-interp";
            return CaptureRdp(span, args[4]);
        }

        // N64JitDiff <rom> <warmup> <span> profile: sample where the recompiled run spends time.
        if (engine == "profile")
            return Profile(span);

        // N64JitDiff <rom> <warmup> 0 edge: branches in the last word of SP DMEM, whose
        // delay slots are the first word of IMEM (the next compile window).
        if (engine == "edge")
            return EdgeTests();

        byte[] snapshot = Save();
        bool jit = engine == "jit" || engine == "jit+rsp";
        bool rsp = engine == "jit+rsp" || engine == "jit+rsp-fresh";
        rspFresh = engine == "jit+rsp-fresh";
        if (rspFresh) jit = true;

        // Candidate first: it decides how many instructions each iteration runs (the
        // recompiler's chain stops at block boundaries); the reference then runs the
        // interpreter for exactly that many, so both see the hardware at the same points.
        var counts = new long[span];
        var candidate = new ulong[span];
        rspMode = rsp ? 1 : 0;
        sw.Restart();
        for (int i = 0; i < span; i++)
        {
            if (traceIterations)
                Console.Error.WriteLine($"{i}: PC 0x{cpu.runState->GlobalIndex << 2:X16}");
            long t0 = Stopwatch.GetTimestamp();
            counts[i] = jit ? cpu.RunX86Chain(CPUCycleLimit) : cpu.RunX(CPUCycleLimit);
            candidateCpuTicks += Stopwatch.GetTimestamp() - t0;
            long h0 = Stopwatch.GetTimestamp();
            int hw = counts[i] <= 0 ? -1 : Hardware(counts[i]);
            hardwareTicks += Stopwatch.GetTimestamp() - h0;
            if (counts[i] <= 0 || hw < 0)
            {
                Console.WriteLine($"candidate failed at {i} ({counts[i]}): {cpu.LastError}");
                return 1;
            }
            candidate[i] = Hash(i % 64 == 63);
            rspRunsAfter.Add(rspCounts.Count);
            if (args.Length > 5 && i == int.Parse(args[5])) firstPass = Components();
        }
        long candidateMs = sw.ElapsedMilliseconds;
        ulong candidateRam = RamHash();
        byte[] candidateEnd = NormalizedState();

        if (args.Length > 4 && args[4] == "twice")
        {
            // The candidate again from the same snapshot: is it deterministic?
            Load(snapshot);
            rspMode = rsp ? 1 : 0;
            rspCounts.Clear();
            for (int i = 0; i < span; i++)
            {
                long c = jit ? cpu.RunX86Chain(CPUCycleLimit) : cpu.RunX(CPUCycleLimit);
                Hardware(c);
                if (args.Length > 5 && i == int.Parse(args[5]) && firstPass != null)
                {
                    var second = Components();
                    foreach (var kv in firstPass)
                        if (second[kv.Key] != kv.Value) Console.WriteLine($"    first run {kv.Key} = 0x{kv.Value:X}, after reload 0x{second[kv.Key]:X}");
                }
                if (c != counts[i] || Hash(i % 64 == 63) != candidate[i])
                {
                    Console.WriteLine($"candidate NOT deterministic: iteration {i} ({c} vs {counts[i]} instructions)");
                    return 1;
                }
            }
            Console.WriteLine("candidate deterministic across a reload");
            return 0;
        }
        Load(snapshot);
        rspMode = rsp ? 2 : 0;
        rspReplay = 0;
        sw.Restart();
        for (int i = 0; i < span; i++)
        {
            long t1 = Stopwatch.GetTimestamp();
            int interpreted = Interpret(counts[i]);
            referenceCpuTicks += Stopwatch.GetTimestamp() - t1;
            if (interpreted < 0 || Hardware(counts[i]) < 0)
            {
                Console.WriteLine($"reference failed at {i}: {cpu.LastError}");
                return 2;
            }
            ulong h = Hash(i % 64 == 63);
            if (h != candidate[i])
            {
                Console.WriteLine($"DIVERGED at iteration {i} ({counts[i]} instructions; reference PC 0x{cpu.runState->GlobalIndex << 2:X16})");
                if (rsp)
                    RspBisect(snapshot, counts, i);
                else
                {
                    Report(snapshot, counts, i, jit);
                    if (jit)
                        Bisect(snapshot, counts, i);
                }
                return 1;
            }
        }
        long referenceMs = sw.ElapsedMilliseconds;
        bool ramSame = RamHash() == candidateRam;
        bool stateSame = NormalizedState().AsSpan().SequenceEqual(candidateEnd);
        long total = 0;
        foreach (long c in counts) total += c;
        double candidateMips = total / (candidateCpuTicks / (double)Stopwatch.Frequency) / 1e6;
        double referenceMips = total / (referenceCpuTicks / (double)Stopwatch.Frequency) / 1e6;
        double compileSeconds = JITx86_VR4300.CompileTicks / (double)Stopwatch.Frequency;
        double runSeconds = candidateCpuTicks / (double)Stopwatch.Frequency - compileSeconds;
        double f = Stopwatch.Frequency;
        Console.WriteLine($"candidate time: CPU {candidateCpuTicks / f * 1000:0} ms, RSP {rspTicks / f * 1000:0} ms ({rspInstructions} instructions, {rspInstructions / (rspTicks / f) / 1e6:0.0} MIPS), " +
            $"rest of the hardware {(hardwareTicks - rspTicks) / f * 1000:0} ms, {bus.vi.Frames} VI frames");
        Console.WriteLine($"CPU only: candidate {candidateMips:0.0} MIPS, interpreter {referenceMips:0.0} MIPS; {JITx86_VR4300.CompiledBlocks} blocks compiled in {compileSeconds * 1000:0} ms; " +
            $"compiled code alone {total / runSeconds / 1e6:0.0} MIPS; RSP: {JITx86_RSP.CompiledBlocks} blocks compiled over {rspCounts.Count} runs");
        Console.WriteLine($"{span} iterations identical ({total} instructions); RDRAM {(ramSame ? "identical" : "DIFFERS")}, full state {(stateSame ? "identical" : "DIFFERS")}; " +
            $"reference {referenceMs} ms, candidate {candidateMs} ms; PC 0x{cpu.runState->GlobalIndex << 2:X16}, VI frames {bus.vi.Frames}");
        return ramSame && stateSame ? 0 : 1;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint SuspendThread(IntPtr thread);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool GetThreadContext(IntPtr thread, IntPtr context);

    static int Profile(int span)
    {
        // Compile everything once, then sample a second pass from the same state.
        byte[] start = Save();
        for (int i = 0; i < span; i++) { long c = cpu.RunX86Chain(CPUCycleLimit); if (c <= 0) return 1; Hardware(c); }
        Load(start);
        for (int i = 0; i < span; i++) { long c = cpu.RunX86Chain(CPUCycleLimit); if (c <= 0) return 1; Hardware(c); }
        Load(start);
        // (Load drops the code: the timed pass recompiles once; samples in compile land in "other".)
        IntPtr thread = OpenThread(0x1FFFFF, false, GetCurrentThreadId());
        ulong[] samples = new ulong[4_000_000];
        int count = 0;
        bool stop = false;
        IntPtr context = System.Runtime.InteropServices.Marshal.AllocHGlobal(1232 + 16);
        IntPtr aligned = (IntPtr)(((long)context + 15) & ~15L);
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref stop) && count < samples.Length)
            {
                *(uint*)(aligned + 0x30) = 0x100001;   // CONTEXT_CONTROL
                SuspendThread(thread);
                bool ok = GetThreadContext(thread, aligned);
                ResumeThread(thread);
                if (ok) samples[count++] = *(ulong*)(aligned + 0xF8);
                Thread.SpinWait(2000);
            }
        });
        long cpuTicks = 0, total = 0;
        sampler.Start();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < span; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            long c = cpu.RunX86Chain(CPUCycleLimit);
            cpuTicks += Stopwatch.GetTimestamp() - t0;
            if (c <= 0) return 1;
            total += c;
            Hardware(c);
        }
        Volatile.Write(ref stop, true);
        sampler.Join();
        Console.WriteLine($"{total} instructions, CPU {total / (cpuTicks / (double)Stopwatch.Frequency) / 1e6:0.0} MIPS (incl. one compile); {count} samples");

        // Block starts: every compiled head in the code cache.
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        Type jt = typeof(JITx86_VR4300);
        var blocks = new List<(ulong start, ulong guest)>();
        PX86.VR4300.ICacheEntry* cache = cpu.CodeICache;
        for (int i = 0; i < CPU.CodeICacheEntries; i++)
            if (cache[i].isBlockHead && cache[i].x86DelegatePtr != IntPtr.Zero)
                blocks.Add(((ulong)(long)cache[i].x86DelegatePtr, cache[i].PC));
        blocks.Sort((a, b) => a.start.CompareTo(b.start));
        ulong[] starts = blocks.ConvertAll(b => b.start).ToArray();

        var labels = new List<(string name, ulong at)>
        {
            ("chain:entry", chainBase),
            ("chain:generic link", (ulong)(long)(IntPtr)jt.GetField("_vrChainLinkPtr", flags)!.GetValue(null)!),
            ("chain:normal/static link", (ulong)(long)(IntPtr)jt.GetField("_vrNormalChainLinkPtr", flags)!.GetValue(null)!),
            ("chain:interrupt/exception", (ulong)(long)JITx86_VR4300.InterruptLinkPtr),
            ("chain:InterruptCheck", (ulong)(long)JITx86_VR4300.InterruptCheckPtr),
            ("chain:CompareRefresh", (ulong)(long)JITx86_VR4300.CompareRefreshPtr),
            ("chain:StatusRefresh", (ulong)(long)JITx86_VR4300.StatusRefreshPtr),
            ("chain:RandomSync", (ulong)(long)JITx86_VR4300.RandomSyncPtr),
        };
        labels.Sort((a, b) => a.at.CompareTo(b.at));
        ulong chainEnd = labels[^1].at + 0x200;
        var buckets = new Dictionary<string, int>();
        var blockHits = new Dictionary<ulong, int>();
        for (int n = 0; n < count; n++)
        {
            ulong rip = samples[n];
            string key;
            if (rip >= chainBase && rip < chainEnd)
            {
                key = labels[0].name;
                foreach (var l in labels) if (rip >= l.at) key = l.name;
                if (key == "chain:entry")
                    key = rip - chainBase < 0x80 ? "chain:entry" : "chain:loop/lookup";
            }
            else
            {
                int b = Array.BinarySearch(starts, rip);
                if (b < 0) b = ~b - 1;
                if (b >= 0 && rip - starts[b] < 0x10000)
                {
                    key = "compiled blocks";
                    blockHits[blocks[b].guest] = blockHits.GetValueOrDefault(blocks[b].guest) + 1;
                }
                else key = "other (managed: slow paths, hardware callbacks, compile)";
            }
            buckets[key] = buckets.GetValueOrDefault(key) + 1;
        }
        foreach (var kv in buckets.OrderByDescending(k => k.Value))
            Console.WriteLine($"  {kv.Value * 100.0 / count,6:0.0}%  {kv.Key}");
        Console.WriteLine("  hottest blocks:");
        foreach (var kv in blockHits.OrderByDescending(k => k.Value).Take(12))
            Console.WriteLine($"    {kv.Value * 100.0 / count,6:0.0}%  0x{kv.Key:X8}");
        return 0;
    }

    static int EdgeTests()
    {
        uint addiu(int rt, int rs, int imm) => 0x24000000u | (uint)(rs << 21) | (uint)(rt << 16) | (ushort)imm;
        uint branch(uint op, int rs, int rt, int off) => op | (uint)(rs << 21) | (uint)(rt << 16) | (ushort)off;
        var cases = new (string name, uint word)[]
        {
            ("beq taken", branch(0x10000000u, 0, 0, 4)),
            ("bne not taken", branch(0x14000000u, 0, 0, 4)),
            ("bnel not taken (slot skipped)", branch(0x54000000u, 0, 0, 4)),
            ("beql taken", branch(0x50000000u, 0, 0, 4)),
            ("bgezal taken (link)", branch(0x04110000u, 0, 0, 4)),
            ("jal", 0x0C000000u | ((0xA4001010u >> 2) & 0x3ffffff)),
            ("jr r8", (8u << 21) | 0x08u),
            ("jalr r8 -> r31", (8u << 21) | (31u << 11) | 0x09u),
        };
        byte[] baseline = Save();
        int failures = 0;
        foreach (var (name, word) in cases)
        {
            Load(baseline);
            Span<uint> dmem = RAM.SP_DMEM, imem = RAM.SP_IMEM;
            dmem.Clear(); imem.Clear();
            dmem[0xFF8 / 4] = addiu(12, 0, 3);
            dmem[0xFFC / 4] = word;
            imem[0] = addiu(9, 0, 7);            // the delay slot
            imem[1] = addiu(13, 0, 5);           // the fall-through
            imem[4] = addiu(10, 0, 9);           // the target
            imem[5] = addiu(11, 0, 1);
            RAM.CPU_REGISTERS[8] = 0xFFFFFFFFA4001010UL;
            cpu.runState->GlobalIndex = 0xFFFFFFFFA4000FF8UL >> 2;
            cpu.runState->BranchPending = 0;
            byte[] start = Save();
            long ran = 0;
            for (int n = 0; n < 4 && ran < 7; n++)
            {
                long c = cpu.RunX86Chain(1);
                if (c <= 0) { Console.WriteLine($"  {name}: chain failed ({c}): {cpu.LastError}"); failures++; goto next; }
                ran += c;
            }
            ulong jitHash = Hash(false);
            ulong jitPc = cpu.runState->GlobalIndex << 2;
            Load(start);
            Interpret(ran);
            bool same = Hash(false) == jitHash;
            Console.WriteLine($"  {name}: {ran} instructions, PC 0x{jitPc:X16} -> {(same ? "identical" : "DIFFERS (reference PC 0x" + (cpu.runState->GlobalIndex << 2).ToString("X16") + ")")}");
            if (!same) failures++;
        next:;
        }
        Console.WriteLine(failures == 0 ? "edge branches: all identical" : $"edge branches: {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    // The interpreter for exactly `count` instructions (RunX stops after each exception).
    static int Interpret(long count)
    {
        long ran = 0;
        while (ran < count)
        {
            long r = cpu.RunX(count - ran);
            if (r <= 0)
                return -1;
            ran += r;
        }
        return 0;
    }

    // rdpcap: the iteration whose RSP run is single-stepped and logged (-1: none).
    static long iteration, stepIteration = -1;
    static bool captureInterpreter, lastHalted = true, dumpOnReverse = true;
    static readonly Queue<string> taskLog = new();
    static readonly List<string> mtcLog = new();
    static bool statsMode;
    static int statsPending;
    static readonly DPC.DrawOperation[] statsBatch = new DPC.DrawOperation[DPC.MaximumOperations];
    static long statsOps, statsSyncs, statsSegments, statsTiles, statsMaxSegments;
    static readonly RDPSegment[] statsSegmentBuffer = new RDPSegment[DPC.MaximumOperations];
    static readonly bool[] statsLoadBuffer = new bool[DPC.MaximumOperations];
    static readonly byte[] statsVariantBuffer = new byte[DPC.MaximumOperations];

    static readonly Queue<string> rspSteps = new();
    static readonly Queue<string> dpcTrail = new();
    static uint trailStart, trailEnd, trailStatus;
    static void Trail(string who)
    {
        if (bus.dpc.Start == trailStart && bus.dpc.End == trailEnd && bus.dpc.Status == trailStatus) return;
        dpcTrail.Enqueue($"{who}: start 0x{bus.dpc.Start:X} end 0x{bus.dpc.End:X} current 0x{bus.dpc.Current:X} status 0x{bus.dpc.Status:X} (VR4300 PC 0x{cpu.runState->GlobalIndex << 2:X}, SP PC 0x{bus.sp.Processor.State->PC:X}, SP status 0x{bus.sp.State->Status:X}, frame {bus.vi.Frames})");
        if (dpcTrail.Count > 24) dpcTrail.Dequeue();
        trailStart = bus.dpc.Start; trailEnd = bus.dpc.End; trailStatus = bus.dpc.Status;
    }

    static int Iterate(bool jit)
    {
        long cpuCycles = jit ? cpu.RunX86Chain(CPUCycleLimit) : cpu.RunX(CPUCycleLimit);
        if (cpuCycles <= 0)
            return -1;
        Trail("cpu");
        return Hardware(cpuCycles);
    }

    // The rest of one main-loop iteration (Program.RunEmulator), the RDP reduced to its
    // CPU-visible side.
    static int Hardware(long cpuCycles)
    {
        long rcpCycles = cpuCycles * 2 / 3;
        rspCyclesPending += rcpCycles;
        // Task log: each RSP start (halt cleared) with the OSTask header in DMEM.
        bool halted = (bus.sp.State->Status & 1u) != 0;
        if (!halted && lastHalted)
        {
            taskLog.Enqueue($"task start: type {RAM.SP_DMEM[0xFC0 / 4]} flags 0x{RAM.SP_DMEM[0xFC4 / 4]:X} PC 0x{bus.sp.State->PC:X} status 0x{bus.sp.State->Status:X} data 0x{RAM.SP_DMEM[0xFF0 / 4]:X} yield 0x{RAM.SP_DMEM[0xFF8 / 4]:X} frame {bus.vi.Frames} iter {iteration}");
            if (taskLog.Count > 40) taskLog.Dequeue();
        }
        else if (halted && !lastHalted)
        {
            taskLog.Enqueue($"  halt: status 0x{bus.sp.State->Status:X} PC 0x{bus.sp.State->PC:X} iter {iteration}");
            if (taskLog.Count > 40) taskLog.Dequeue();
        }
        lastHalted = halted;
        // As the emulator's loop: the RSP resumes after each RDP submission the RDP takes.
        for (bool resume = true; resume; )
        {
        resume = false;
        if ((bus.sp.State->Status & 3u) != 0)
            rspCyclesPending = 0;
        else if (!bus.dpc.SubmissionPending && rspCyclesPending > 0)
        {
            resume = true;
            int rspBudget = (int)Math.Min(rspCyclesPending, int.MaxValue);
            // RSP lockstep: the recompiler's run decides the count; the reference
            // interpreter replays exactly that many.
            int rspCycles;
            long rspStart = Stopwatch.GetTimestamp();
            if (rspMode == 1)
            {
                if (rspFresh)
                {
                    System.Runtime.InteropServices.NativeMemory.Clear(bus.sp.Processor.instructionCache, 1024 * (nuint)sizeof(PX86.RSP.ICacheEntry));
                    JITx86_RSP.ResetJitMetadata();
                }
                rspCycles = (int)bus.sp.Processor.RunX86Chain(rspBudget);
                rspCounts.Add(rspCycles);
            }
            else if (rspMode == 2)
                rspCycles = bus.sp.Processor.RunX(rspCounts[rspReplay++]);
            else if (stepIteration >= 0 && iteration >= stepIteration)
            {
                rspCycles = 0;
                var rs = bus.sp.Processor.State;
                while (rspCycles < rspBudget && (bus.sp.State->Status & 3u) == 0 && !bus.dpc.SubmissionPending)
                {
                    uint pc = rs->PC & 0xffc;
                    uint word = RAM.SP_IMEM[pc >> 2];
                    uint[] before = new uint[32];
                    for (int g = 0; g < 32; g++) before[g] = rs->Gpr[g];
                    int ran = bus.sp.Processor.RunX(1);
                    if (ran <= 0) { rspCycles = ran; break; }
                    rspCycles += ran;
                    string changes = "";
                    for (int g = 1; g < 32; g++) if (rs->Gpr[g] != before[g]) changes += $" r{g}=0x{rs->Gpr[g]:X}";
                    rspSteps.Enqueue($"{pc:X3}: {word:X8}{changes}");
                    if (rspSteps.Count > 4000) rspSteps.Dequeue();
                    if ((word >> 21) == 0x204)
                    {
                        int rd = (int)((word >> 11) & 31), rt = (int)((word >> 16) & 31);
                        mtcLog.Add($"iter {iteration} {pc:X3}: mtc0 c{rd} = 0x{rs->Gpr[rt]:X}" +
                            (rd == 2 || rd == 3 ? $" (mem 0x{bus.sp.MemAddress:X} dram 0x{bus.sp.DramAddress:X} after)" : ""));
                    }
                }
            }
            else
                rspCycles = bus.sp.Processor.RunX(rspBudget);
            if (rspMode == 1) { rspTicks += Stopwatch.GetTimestamp() - rspStart; rspInstructions += rspCycles; }
            if (rspCycles < 0)
            {
                Console.WriteLine($"RSP failed ({rspCycles}) at IMEM 0x{bus.sp.Processor.FaultPC:X3} word 0x{bus.sp.Processor.FaultInstruction:X8}");
                return -1;
            }
            rspCyclesPending -= rspCycles;
            if ((bus.sp.State->Status & 2u) != 0 && (bus.sp.State->Status & 0x40u) != 0)
                bus.mi.Pending |= MI.SP;
            if ((bus.sp.State->Status & 3u) != 0)
                rspCyclesPending = 0;
        }

        if ((bus.dpc.Status & 2u) == 0 && bus.dpc.Current < bus.dpc.End)
        {
            Trail("rsp");
            if (bus.dpc.Prepare(out uint completedAddress, out bool fullSync) < 0)
            {
                foreach (string line in dpcTrail) Console.WriteLine("  " + line);
                foreach (string line in rspSteps) Console.WriteLine("    " + line);
                foreach (string line in taskLog) Console.WriteLine("T " + line);
                foreach (string line in mtcLog) Console.WriteLine("M " + line);
                Console.WriteLine($"DPC: {bus.dpc.Error} (VI frame {bus.vi.Frames}, status 0x{bus.dpc.Status:X}, start 0x{bus.dpc.Start:X}, current 0x{bus.dpc.Current:X}, end 0x{bus.dpc.End:X})");
                return -1;
            }
            bus.dpc.Complete(completedAddress);
            if (captureState != 0)
                CaptureOperations(fullSync);
            if (statsMode)
            {
                // As the renderer batches: until a full sync or 1024 operations.
                int n = bus.dpc.OperationCount;
                for (int k = 0; k < n && statsPending < statsBatch.Length; k++)
                    statsBatch[statsPending++] = bus.dpc.Operations[k];
                statsOps += n;
                if (fullSync) statsSyncs++;
                if ((fullSync || statsPending >= 1024) && statsPending > 0)
                {
                    fixed (DPC.DrawOperation* ops = statsBatch)
                    fixed (RDPSegment* seg = statsSegmentBuffer)
                    fixed (bool* loads = statsLoadBuffer)
                    fixed (byte* variants = statsVariantBuffer)
                    {
                        int count = RDPSegments.Build(ops, statsPending, seg, loads, variants);
                        statsSegments += count;
                        statsMaxSegments = Math.Max(statsMaxSegments, count);
                        for (int k = 0; k < count; k++) statsTiles += (long)seg[k].TilesX * seg[k].TilesY;
                    }
                    statsPending = 0;
                }
            }
            // No renderer: decoded operations are dropped.
            bus.dpc.OperationCount = 0;
            if (fullSync)
                bus.mi.Pending |= MI.DP;
        }
        if (stepIteration >= 0 && bus.dpc.End < bus.dpc.Current && dumpOnReverse)
        {
            dumpOnReverse = false;
            foreach (string line in rspSteps) Console.WriteLine("    " + line);
            Console.WriteLine($"REVERSE at iteration {iteration}: current 0x{bus.dpc.Current:X} end 0x{bus.dpc.End:X}");
        }
        resume = resume && (bus.sp.State->Status & 3u) == 0 && rspCyclesPending > 0 && !bus.dpc.SubmissionPending;
        }

        // As the emulator: PI DMA advances by the CPU slice; SI completes at its write.
        if (bus.pi.Busy)
            bus.pi.RunX(cpuCycles);
        long videoCycles = cpuCycles * bus.vi.VideoClock / CPUClockHz;
        if (bus.vi.Running && videoCycles > 0 && bus.vi.RunX(videoCycles) < 0)
            return -1;
        if (bus.ai.Running() && videoCycles > 0 && bus.ai.RunX(videoCycles) < 0)
            return -1;

        cpu.CPr[CPU.Cause] = (cpu.CPr[CPU.Cause] & ~0x400UL) |
            ((bus.mi.Pending & bus.mi.Mask) != 0 ? 0x400UL : 0UL);
        return 0;
    }

    static int LoadSavestate(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Read);
        var stateEntry = zip.GetEntry("state.sbin");
        if (stateEntry == null) { Console.WriteLine("savestate: no state.sbin"); return -1; }
        using var entry = stateEntry.Open();
        byte[] expected = new byte[32];
        entry.ReadExactly(expected);
        byte[] bytes = new byte[(int)stateEntry.Length - 32];
        entry.ReadExactly(bytes);
        using var input = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(input);
        if (!reader.ReadBytes(12).AsSpan().SequenceEqual("PX86N64STATE"u8)) { Console.WriteLine("savestate: bad header"); return -1; }
        int version = reader.ReadInt32();
        if (!reader.ReadBytes(32).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(bus.cartridge.ROM.AsSpan(0, bus.cartridge.ROMSize))))
        { Console.WriteLine("savestate: made with another ROM"); return -1; }
        cpu.ReadState(reader);
        bus.ReadState(reader, version, out long rspPending);
        cpu.tlb.ConfigureRDRAM();
        Console.WriteLine($"savestate v{version} loaded: VI frame {bus.vi.Frames}, PC 0x{cpu.runState->GlobalIndex << 2:X16}");
        return 0;
    }

    static void CaptureOperations(bool fullSync)
    {
        if (captureState == 1)
        {
            if (!fullSync)
                return;
            captureRam = new byte[RAM.RDRAMSize];
            new ReadOnlySpan<byte>(RAM.RDRAMPtr, (int)RAM.RDRAMSize).CopyTo(captureRam);
            captureState = 2;
            return;
        }
        if (captureState != 2)
            return;
        int count = bus.dpc.OperationCount;
        byte[] ops = new byte[count * sizeof(DPC.DrawOperation)];
        new ReadOnlySpan<byte>(bus.dpc.Operations, ops.Length).CopyTo(ops);
        captureOps.Add(ops);
        captureCount += count;
        if (!fullSync)
            return;
        captureFrames.Add(captureCount);
        if (captureFrames.Count == captureTarget)
            captureState = 3;
    }

    static int CaptureRdp(int frames, string path)
    {
        captureTarget = Math.Max(1, frames);
        // [start VI frame]: capture from there, pressing A (and Start) for 5 frames every
        // 60 frames from frame 360 until 30 frames before it, to walk through menus.
        ulong startFrame = Environment.GetCommandLineArgs().Length > 7 ? ulong.Parse(Environment.GetCommandLineArgs()[7]) : 0;
        if (startFrame != 0)
        {
            captureState = 0;
            while (bus.vi.Frames < startFrame)
            {
                ulong f = bus.vi.Frames;
                bool press = f >= 360 && f + 30 < startFrame && (f % 60) < 5;
                bus.pif.controller.SetState(press ? (ushort)(Controller.A | Controller.Start) : (ushort)0, 0, 0);
                if (Iterate(true) < 0) { Console.WriteLine("menu run failed"); return 2; }
            }
            bus.pif.controller.SetState(0, 0, 0);
            captureState = 1;
        }
        if (Environment.GetCommandLineArgs().Length > 6) stepIteration = long.Parse(Environment.GetCommandLineArgs()[6]);
        captureState = 1;
        for (long n = 0; captureState != 3; n++)
        {
            iteration = n;
            if (Iterate(!captureInterpreter) < 0)
            {
                Console.WriteLine($"capture run failed at iteration {n}: {cpu.LastError}");
                return 2;
            }
            if (n > (stepIteration >= 0 ? stepIteration + 200_000 : 20_000_000))
            {
                Console.WriteLine("no full syncs");
                foreach (string line in dpcTrail) Console.WriteLine("  " + line);
                foreach (string line in taskLog) Console.WriteLine("T " + line);
                Console.WriteLine($"VR4300 PC 0x{cpu.runState->GlobalIndex << 2:X}, SP status 0x{bus.sp.State->Status:X} PC 0x{bus.sp.State->PC:X}, DPC status 0x{bus.dpc.Status:X} start 0x{bus.dpc.Start:X} current 0x{bus.dpc.Current:X} end 0x{bus.dpc.End:X}, MI pending 0x{bus.mi.Pending:X} mask 0x{bus.mi.Mask:X}, VI frame {bus.vi.Frames}");
                for (int k = 0; k < 40 && rspSteps.Count > 0; k++) rspSteps.Dequeue();
                foreach (string line in rspSteps.TakeLast(40)) Console.WriteLine("    " + line);
                return 2;
            }
        }
        using var file = new BinaryWriter(File.Create(path));
        file.Write("RDPC"u8);
        file.Write(1);
        file.Write(captureFrames.Count);
        file.Write(captureCount);
        foreach (int end in captureFrames)
            file.Write(end);
        file.Write(captureRam);
        foreach (byte[] ops in captureOps)
            file.Write(ops);
        Console.WriteLine($"captured {captureCount} operations in {captureFrames.Count} batches, VI frame {bus.vi.Frames} -> {path}");
        return 0;
    }

    static ulong Mix(ulong h, ulong v) => (h ^ v) * 0x100000001B3UL;

    // CPU registers, FPU, COP0, run state and the interface clocks; RDRAM every 64 iterations.
    static ulong Hash(bool withRam)
    {
        ulong h = 0xCBF29CE484222325UL;
        // GPr[32] (DATA) and GPr[33] (FETCH) are the interpreter's bus scratch.
        for (int i = 0; i < RAM.CPU_REGISTERS.Length; i++)
            if (i != CPU.DATA && i != CPU.FETCH) h = Mix(h, RAM.CPU_REGISTERS[i]);
        foreach (ulong v in cpu.FPU_REGISTERS) h = Mix(h, v);
        h = Mix(h, cpu.runState->FCR31);
        // The architectural run state; the rest is each engine's scratch.
        CPU.RuntimeState* rs = cpu.runState;
        h = Mix(h, rs->GlobalIndex); h = Mix(h, rs->BranchPending);
        h = Mix(h, rs->BranchPending != 0 ? rs->BranchIndex : 0);
        h = Mix(h, rs->Linked); h = Mix(h, rs->CountPhase); h = Mix(h, *cpu.tlb.Mode);
        foreach (PX86.N64Emulator.Memory.TLB.Entry e in cpu.tlb.Entries)
        {
            h = Mix(h, e.EntryHi); h = Mix(h, e.EntryLo0); h = Mix(h, e.EntryLo1); h = Mix(h, e.PageMask); h = Mix(h, e.Defined);
        }
        RSP.RspState* st = bus.sp.Processor.State;
        byte* sb = (byte*)st;
        for (int i = 0; i < sizeof(RSP.RspState); i++)
        {
            // Stop is the recompiler's; BranchTarget is scratch unless a jump is pending.
            int stop = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RSP.RspState>("Stop");
            int target = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RSP.RspState>("BranchTarget");
            // VectorScratch is the recompiled vector code's spill space.
            int scratch = (int)System.Runtime.InteropServices.Marshal.OffsetOf<RSP.RspState>("VectorScratch");
            if (i >= scratch && i < scratch + 64) continue;
            if (i == stop || (st->IsBranching == 0 && i >= target && i < target + 4)) continue;
            h = Mix(h, sb[i]);
        }
        foreach (uint w in RAM.SP_DMEM) h = Mix(h, w);
        foreach (uint w in RAM.SP_IMEM) h = Mix(h, w);
        h = Mix(h, bus.mi.Pending); h = Mix(h, bus.vi.Frames); h = Mix(h, (ulong)rspCyclesPending);
        if (withRam) h = Mix(h, RamHash());
        return h;
    }

    static ulong RamHash()
    {
        ulong h = 0xCBF29CE484222325UL;
        ulong* p = (ulong*)RAM.RDRAMPtr;
        int n = RAM.RDRAM.Length / 2;
        for (int i = 0; i < n; i++) h = Mix(h, p[i]);
        return h;
    }

    static byte[] Save()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            cpu.WriteState(w);
            bus.WriteState(w, rspCyclesPending);
        }
        return ms.ToArray();
    }

    static void Load(byte[] state)
    {
        using var ms = new MemoryStream(state, false);
        using var r = new BinaryReader(ms);
        cpu.ReadState(r);
        bus.ReadState(r, int.MaxValue, out rspCyclesPending);
    }

    // The full state with each engine's scratch run-state fields cleared.
    static byte[] NormalizedState()
    {
        CPU.RuntimeState* rs = cpu.runState;
        ulong branchIndex = rs->BranchIndex;
        byte skip = rs->SkipDelay, redirect = rs->Redirect, cop = rs->ExceptionCoprocessor;
        if (rs->BranchPending == 0) rs->BranchIndex = 0;
        rs->SkipDelay = 0; rs->Redirect = 0; rs->ExceptionCoprocessor = 0;
        RSP.RspState* rst = bus.sp.Processor.State;
        uint rspTarget = rst->BranchTarget;
        byte rspStop = rst->Stop;
        if (rst->IsBranching == 0) rst->BranchTarget = 0;
        rst->Stop = 0;
        ulong data = RAM.CPU_REGISTERS[CPU.DATA], fetch = RAM.CPU_REGISTERS[CPU.FETCH];
        RAM.CPU_REGISTERS[CPU.DATA] = 0; RAM.CPU_REGISTERS[CPU.FETCH] = 0;
        byte[] state = Save();
        RAM.CPU_REGISTERS[CPU.DATA] = data; RAM.CPU_REGISTERS[CPU.FETCH] = fetch;
        rst->BranchTarget = rspTarget;
        rst->Stop = rspStop;
        rs->BranchIndex = branchIndex; rs->SkipDelay = skip; rs->Redirect = redirect; rs->ExceptionCoprocessor = cop;
        return state;
    }

    // The diverging iteration: replay the reference to its RSP run, then step the RSP
    // recompiler one dispatch at a time against the interpreter.
    static void RspBisect(byte[] snapshot, long[] counts, int at)
    {
        Load(snapshot);
        rspMode = 2; rspReplay = 0;
        for (int i = 0; i < at; i++) { Interpret(counts[i]); Hardware(counts[i]); }
        int firstRun = rspReplay;
        int lastRun = rspRunsAfter[at];
        Interpret(counts[at]);
        if (firstRun >= lastRun) { Console.WriteLine("  no RSP run in this iteration: the difference is elsewhere"); rspMode = 0; return; }
        Console.WriteLine($"  RSP run {firstRun} ({rspCounts[firstRun]} instructions) from IMEM 0x{bus.sp.State->PC:X3}");
        RSP r = bus.sp.Processor;
        int remaining = rspCounts[firstRun];
        for (int k = 0; remaining > 0; k++)
        {
            // Both engines from the same (reference) state, the candidate's count.
            byte[] before = Save();
            uint pc = bus.sp.State->PC;
            int c = (int)r.RunX86Chain(1);
            if (c <= 0) { Console.WriteLine($"  RSP chain stopped ({c}) at 0x{pc:X3}"); return; }
            ulong candidateHash = RspHash();
            byte[] candidateState = Save();
            Load(before);
            r.RunX(c);
            remaining -= c;
            if (RspHash() == candidateHash) continue;
            var steps = new List<(int count, uint pc, ulong hash)> { (c, pc, candidateHash) };
            int kk = k; k = 0;
            Console.WriteLine($"  first differing RSP dispatch #{kk} from IMEM 0x{pc:X3} ({c} instructions)");
            RSP.RspState refState = *r.State;
            uint[] refDmem = (uint[])RAM.SP_DMEM.Clone();
            Load(candidateState);
            RSP.RspState* c2 = r.State;
            for (int i = 0; i < 32; i++)
                if (refState.Gpr[i] != c2->Gpr[i]) Console.WriteLine($"    r{i}: reference 0x{refState.Gpr[i]:X8} candidate 0x{c2->Gpr[i]:X8}");
            for (int i = 0; i < 256; i++)
                if (refState.Vector[i] != c2->Vector[i]) Console.WriteLine($"    v{i >> 3}[{i & 7}]: reference 0x{refState.Vector[i]:X4} candidate 0x{c2->Vector[i]:X4}");
            for (int i = 0; i < 8; i++)
                if (RSP.AccumulatorValue(&refState, i) != RSP.AccumulatorValue(c2, i)) Console.WriteLine($"    acc[{i}]: reference 0x{RSP.AccumulatorValue(&refState, i):X12} candidate 0x{RSP.AccumulatorValue(c2, i):X12}");
            if (refState.Vco != c2->Vco || refState.Vcc != c2->Vcc || refState.Vce != c2->Vce)
                Console.WriteLine($"    vco/vcc/vce: reference {refState.Vco:X4}/{refState.Vcc:X4}/{refState.Vce:X2} candidate {c2->Vco:X4}/{c2->Vcc:X4}/{c2->Vce:X2}");
            if (refState.PC != c2->PC || refState.Status != c2->Status || refState.IsBranching != c2->IsBranching)
                Console.WriteLine($"    PC/Status/branching: reference {refState.PC:X3}/{refState.Status:X}/{refState.IsBranching} candidate {c2->PC:X3}/{c2->Status:X}/{c2->IsBranching}");
            if (refState.DividerResult != c2->DividerResult || refState.DividerInput != c2->DividerInput || refState.DividerHigh != c2->DividerHigh)
                Console.WriteLine($"    divider: reference {refState.DividerResult:X8}/{refState.DividerInput:X8}/{refState.DividerHigh} candidate {c2->DividerResult:X8}/{c2->DividerInput:X8}/{c2->DividerHigh}");
            for (int i = 0, shown = 0; i < 1024 && shown < 12; i++)
                if (refDmem[i] != RAM.SP_DMEM[i]) { Console.WriteLine($"    DMEM 0x{i * 4:X3}: reference 0x{refDmem[i]:X8} candidate 0x{RAM.SP_DMEM[i]:X8}"); shown++; }
            Load(before);
            {
                IntPtr mem = JITx86_RSP.RecompileChain(r, (int)(steps[k].pc >> 2));
                if (mem != IntPtr.Zero)
                {
                    byte[] code = new byte[8192];
                    System.Runtime.InteropServices.Marshal.Copy(mem, code, 0, code.Length);
                    File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "rsp_block.bin"), code);
                    Console.WriteLine($"  block dumped (0x{(long)mem:X}); links normal 0x{(long)(IntPtr)typeof(JITx86_RSP).GetField("_rspNormalChainLinkPtr", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!:X}");
                }
                Load(before);
            }
            Console.WriteLine("  interpreter path:");
            for (int n = 0; n < steps[k].count && n < 300; n++)
            {
                uint ipc = bus.sp.State->PC;
                uint word = RAM.SP_IMEM[ipc >> 2];
                Console.WriteLine($"    {ipc:X3}: {word:X8} {PX86.RSP.Disassemble(word)}");
                if (r.RunX(1) <= 0) break;
            }
            rspMode = 0;
            return;
        }
        Console.WriteLine("  RSP bisect: every dispatch agrees stepped alone; searching the chained run's prefixes");
        // The run start again: the chained run with a growing budget, against the interpreter.
        Load(snapshot);
        rspMode = 2; rspReplay = 0;
        for (int i = 0; i < at; i++) { Interpret(counts[i]); Hardware(counts[i]); }
        Interpret(counts[at]);
        byte[] runStart = Save();
        int budget = 1, previous = 0;
        while (budget <= rspCounts[firstRun])
        {
            Load(runStart);
            int c = (int)r.RunX86Chain(budget);
            ulong ch = RspHash();
            uint cpc = bus.sp.State->PC;
            Load(runStart);
            r.RunX(c);
            if (RspHash() != ch)
            {
                Console.WriteLine($"  chained prefix of {c} instructions differs (the previous boundary, {previous}, agrees); candidate PC 0x{cpc:X3}, reference 0x{bus.sp.State->PC:X3}");
                Load(runStart);
                r.RunX(previous);
                Console.WriteLine($"  the last block runs from IMEM 0x{bus.sp.State->PC:X3}:");
                for (int n = 0; n < c - previous && n < 200; n++)
                {
                    uint ipc = bus.sp.State->PC;
                    uint word = RAM.SP_IMEM[ipc >> 2];
                    Console.WriteLine($"    {ipc:X3}: {word:X8} {PX86.RSP.Disassemble(word)}");
                    if (r.RunX(1) <= 0) break;
                }
                RSP.RspState refState = *r.State;
                uint[] refDmem = (uint[])RAM.SP_DMEM.Clone();
                Load(runStart);
                r.RunX86Chain(budget);
                RSP.RspState* c3 = r.State;
                for (int i = 0; i < 32; i++)
                    if (refState.Gpr[i] != c3->Gpr[i]) Console.WriteLine($"    r{i}: reference 0x{refState.Gpr[i]:X8} candidate 0x{c3->Gpr[i]:X8}");
                for (int i = 0; i < 256; i++)
                    if (refState.Vector[i] != c3->Vector[i]) Console.WriteLine($"    v{i >> 3}[{i & 7}]: reference 0x{refState.Vector[i]:X4} candidate 0x{c3->Vector[i]:X4}");
                for (int i = 0; i < 8; i++)
                    if (RSP.AccumulatorValue(&refState, i) != RSP.AccumulatorValue(c3, i)) Console.WriteLine($"    acc[{i}]: reference 0x{RSP.AccumulatorValue(&refState, i):X12} candidate 0x{RSP.AccumulatorValue(c3, i):X12}");
                if (refState.Vco != c3->Vco || refState.Vcc != c3->Vcc || refState.Vce != c3->Vce)
                    Console.WriteLine($"    vco/vcc/vce: reference {refState.Vco:X4}/{refState.Vcc:X4}/{refState.Vce:X2} candidate {c3->Vco:X4}/{c3->Vcc:X4}/{c3->Vce:X2}");
                if (refState.PC != c3->PC || refState.Status != c3->Status || refState.IsBranching != c3->IsBranching)
                    Console.WriteLine($"    PC/Status/branching: reference {refState.PC:X3}/{refState.Status:X}/{refState.IsBranching} candidate {c3->PC:X3}/{c3->Status:X}/{c3->IsBranching}");
                for (int i = 0, shown = 0; i < 1024 && shown < 12; i++)
                    if (refDmem[i] != RAM.SP_DMEM[i]) { Console.WriteLine($"    DMEM 0x{i * 4:X3}: reference 0x{refDmem[i]:X8} candidate 0x{RAM.SP_DMEM[i]:X8}"); shown++; }
                rspMode = 0;
                return;
            }
            previous = c;
            budget = c + 1;
        }
        Console.WriteLine("  every chained prefix agrees: the difference is outside the RSP run");
        // Both full iterations, component by component.
        Load(snapshot);
        rspMode = 2; rspReplay = 0;
        for (int i = 0; i <= at; i++) { Interpret(counts[i]); Hardware(counts[i]); }
        var a = Components();
        Load(snapshot);
        rspMode = 1; rspCounts.Clear();
        for (int i = 0; i <= at; i++) { long c = cpu.RunX86Chain(CPUCycleLimit); Hardware(c); }
        var b = Components();
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out ulong v) || v != kv.Value)
                Console.WriteLine($"    differs: {kv.Key} (reference 0x{kv.Value:X} candidate 0x{v:X})");
        rspMode = 0;
    }

    static Dictionary<string, ulong> Components()
    {
        var d = new Dictionary<string, ulong>();
        for (int i = 0; i < RAM.CPU_REGISTERS.Length; i++)
            if (i != CPU.DATA && i != CPU.FETCH) d["cpu reg " + i] = RAM.CPU_REGISTERS[i];
        for (int i = 0; i < 32; i++) d["fpr " + i] = cpu.FPU_REGISTERS[i];
        d["GI"] = cpu.runState->GlobalIndex; d["pending"] = cpu.runState->BranchPending;
        RSP.RspState* st = bus.sp.Processor.State;
        for (int i = 0; i < 32; i++) d["rsp r" + i] = st->Gpr[i];
        for (int i = 0; i < 256; i++) d["rsp v" + i] = st->Vector[i];
        for (int i = 0; i < 8; i++) d["rsp acc" + i] = (ulong)RSP.AccumulatorValue(st, i);
        d["rsp vco"] = st->Vco; d["rsp vcc"] = st->Vcc; d["rsp vce"] = st->Vce; d["rsp PC"] = st->PC; d["rsp Status"] = st->Status;
        d["rsp branching"] = st->IsBranching; d["rsp divider"] = (ulong)(uint)st->DividerResult; d["rsp divin"] = (ulong)(uint)st->DividerInput; d["rsp divhigh"] = st->DividerHigh;
        for (int i = 0; i < 1024; i++) d["dmem " + (i * 4).ToString("X3")] = RAM.SP_DMEM[i];
        for (int i = 0; i < 1024; i++) d["imem " + (i * 4).ToString("X3")] = RAM.SP_IMEM[i];
        d["mi pending"] = bus.mi.Pending; d["vi frames"] = (ulong)bus.vi.Frames; d["rsp pending cycles"] = (ulong)rspCyclesPending;
        d["sp mem"] = bus.sp.MemAddress; d["sp dram"] = bus.sp.DramAddress; d["sp sem"] = bus.sp.Semaphore;
        for (int i = 0; i < 8; i++) d["dpc " + i] = bus.dpc.Read(0x04100000u + (uint)(i << 2));
        d["ram"] = RamHash();
        return d;
    }

    static ulong RspHash()
    {
        ulong h = 0xCBF29CE484222325UL;
        RSP.RspState* st = bus.sp.Processor.State;
        for (int i = 0; i < 32; i++) h = Mix(h, st->Gpr[i]);
        for (int i = 0; i < 256; i++) h = Mix(h, st->Vector[i]);
        for (int i = 0; i < 8; i++) h = Mix(h, (ulong)RSP.AccumulatorValue(st, i));
        h = Mix(h, st->Vco); h = Mix(h, st->Vcc); h = Mix(h, st->Vce); h = Mix(h, st->PC); h = Mix(h, st->Status);
        h = Mix(h, st->IsBranching); h = Mix(h, st->IsBranching != 0 ? st->BranchTarget : 0);
        h = Mix(h, (ulong)st->DividerResult); h = Mix(h, (ulong)st->DividerInput); h = Mix(h, st->DividerHigh);
        foreach (uint w in RAM.SP_DMEM) h = Mix(h, w);
        h = Mix(h, bus.sp.MemAddress); h = Mix(h, bus.sp.DramAddress); h = Mix(h, bus.sp.Semaphore);
        for (int i = 0; i < 8; i++) h = Mix(h, bus.dpc.Read(0x04100000u + (uint)(i << 2)));
        return h;
    }

    // From the diverging iteration's start, one chain dispatch at a time (the hardware
    // frozen): the first dispatch whose result differs from the interpreter's.
    static void Bisect(byte[] snapshot, long[] counts, int at)
    {
        Load(snapshot);
        for (int i = 0; i < at; i++) { cpu.RunX86Chain(CPUCycleLimit); Hardware(counts[i]); }
        byte[] start = Save();
        var steps = new List<(long count, ulong pc, ulong hash)>();
        long total = 0;
        while (total < counts[at] + 64)
        {
            ulong pc = cpu.runState->GlobalIndex << 2;
            long c = cpu.RunX86Chain(1);
            if (c <= 0) { Console.WriteLine($"  bisect: chain failed ({c}) at 0x{pc:X16}: {cpu.LastError}"); break; }
            steps.Add((c, pc, Hash(false)));
            total += c;
        }
        Load(start);
        for (int k = 0; k < steps.Count; k++)
        {
            ulong pc = cpu.runState->GlobalIndex << 2;
            byte[] before = Save();
            Interpret(steps[k].count);
            if (Hash(false) != steps[k].hash)
            {
                Console.WriteLine($"  first differing dispatch: #{k} from 0x{steps[k].pc:X16} ({steps[k].count} instructions); reference now 0x{cpu.runState->GlobalIndex << 2:X16}");
                ulong[] refRegs = (ulong[])RAM.CPU_REGISTERS.Clone();
                CPU.RuntimeState refState = *cpu.runState;
                Load(before);
                {
                    var table = cpu.tlb.table;
                    var e = table[(uint)steps[k].pc >> 12];
                    Console.WriteLine($"  map[{(uint)steps[k].pc >> 12:X5}]: mem 0x{(long)e.Memory:X} phys 0x{e.Physical:X8} flags {e.Flags} access {e.Access} type {e.Type}; mode {*cpu.tlb.Mode}; Status 0x{cpu.CPr[CPU.Status]:X8}");
                    int t = cpu.tlb.Translate(steps[k].pc, false, out uint ph, out byte* mm, out byte ty);
                    Console.WriteLine($"  Translate -> {t}, phys 0x{ph:X8}, type {ty}");
                }
                Console.WriteLine($"  before: Random {cpu.CPr[CPU.Random]} Wired {cpu.CPr[CPU.Wired]} Index {cpu.CPr[CPU.Index]} EPC 0x{cpu.CPr[CPU.EPC]:X} Cause 0x{cpu.CPr[CPU.Cause]:X} Count 0x{cpu.CPr[CPU.Count]:X} Compare 0x{cpu.CPr[CPU.Compare]:X} pending {cpu.runState->BranchPending}");
                long rerun = cpu.RunX86Chain(1);
                Console.WriteLine($"  candidate rerun: {rerun} ticks; Random {cpu.CPr[CPU.Random]} Index {cpu.CPr[CPU.Index]} EPC 0x{cpu.CPr[CPU.EPC]:X} Cause 0x{cpu.CPr[CPU.Cause]:X} BadVAddr 0x{cpu.CPr[CPU.BadVAddr]:X}");
                Console.WriteLine($"  candidate now 0x{cpu.runState->GlobalIndex << 2:X16}; pending {refState.BranchPending}/{cpu.runState->BranchPending}");
                for (int i = 0; i < refRegs.Length; i++)
                    if (refRegs[i] != RAM.CPU_REGISTERS[i] && i != CPU.DATA && i != CPU.FETCH)
                        Console.WriteLine($"    [{i}]: reference 0x{refRegs[i]:X16} candidate 0x{RAM.CPU_REGISTERS[i]:X16}");
                Load(before);
                Console.WriteLine("  interpreter path:");
                for (long n = 0; n < steps[k].count + 30 && n < 400; n++)
                {
                    ulong ipc = cpu.runState->GlobalIndex << 2;
                    uint word = 0;
                    if (cpu.tlb.Translate(ipc, false, out _, out byte* mem, out _) == 0 && mem != null) word = *(uint*)mem;
                    Console.WriteLine($"    {ipc:X16}: {word:X8} {PX86.VR4300.Disassemble(word)}");
                    if (cpu.RunX(1) <= 0) break;
                }
                return;
            }
        }
        Console.WriteLine("  bisect: no single dispatch differs (hardware interleaving?)");
    }

    // Re-runs both engines through the diverging iteration and names what differs.
    static void Report(byte[] snapshot, long[] counts, int at, bool jit)
    {
        Load(snapshot);
        for (int i = 0; i <= at; i++) { Interpret(counts[i]); Hardware(counts[i]); }
        ulong[] refAfter = (ulong[])RAM.CPU_REGISTERS.Clone();
        ulong[] refFpu = (ulong[])cpu.FPU_REGISTERS.Clone();
        uint refFcr = cpu.runState->FCR31;
        CPU.RuntimeState refState = *cpu.runState;
        ulong refRam = RamHash();
        uint[] refRdram = RAM.RDRAM.ToArray();
        Load(snapshot);
        for (int i = 0; i <= at; i++)
        {
            long c = jit ? cpu.RunX86Chain(CPUCycleLimit) : cpu.RunX(CPUCycleLimit);
            Hardware(c);
        }
        Console.WriteLine($"  PC reference 0x{refState.GlobalIndex << 2:X16} candidate 0x{cpu.runState->GlobalIndex << 2:X16}; " +
            $"pending {refState.BranchPending}/{cpu.runState->BranchPending}, linked {refState.Linked}/{cpu.runState->Linked}, phase {refState.CountPhase}/{cpu.runState->CountPhase}");
        for (int i = 0; i < refAfter.Length; i++)
            if (refAfter[i] != RAM.CPU_REGISTERS[i] && i != CPU.DATA && i != CPU.FETCH)
            {
                string name = i < 32 ? $"r{i}" : i == 32 ? "DATA" : i == 34 ? "HI" : i == 35 ? "LO" : i >= 36 ? $"cp0[{i - 36}]" : $"[{i}]";
                Console.WriteLine($"  {name}: reference 0x{refAfter[i]:X16} candidate 0x{RAM.CPU_REGISTERS[i]:X16}");
            }
        for (int i = 0; i < refFpu.Length; i++)
            if (refFpu[i] != cpu.FPU_REGISTERS[i])
                Console.WriteLine($"  f{i}: reference 0x{refFpu[i]:X16} candidate 0x{cpu.FPU_REGISTERS[i]:X16}");
        if (refFcr != cpu.runState->FCR31)
            Console.WriteLine($"  FCR31: reference 0x{refFcr:X8} candidate 0x{cpu.runState->FCR31:X8}");
        if (refRam != RamHash())
        {
            Span<uint> now = RAM.RDRAM;
            int shown = 0;
            for (int i = 0; i < refRdram.Length && shown < 16; i++)
                if (refRdram[i] != now[i])
                {
                    Console.WriteLine($"  RDRAM 0x{i * 4:X6}: reference 0x{refRdram[i]:X8} candidate 0x{now[i]:X8}");
                    shown++;
                }
        }
    }
}
