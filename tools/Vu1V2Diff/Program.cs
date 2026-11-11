using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.VU.VU1;

// Vu1V2Diff <F10 dir with vu1_code.bin vu1_data.bin vu1_regs.bin> <pc hex> [cap cycles]
unsafe partial class P
{
    static VU1 vu;
    static bool vec = Environment.GetCommandLineArgs().Contains("--vec");
    static EE ee;
    static byte[] code, data, regs;
    static int pc;
    static bool compiled;
    static Dictionary<int, (int Hit, int Miss, string Last)> gates;
    static bool trace = Environment.GetCommandLineArgs().Contains("--trace");
    static bool traceAll = Environment.GetCommandLineArgs().Contains("--traceall");

    // The old per-row test of all three edges, kept here as the reference for
    // VkHardwareRenderer.TriangleWaveSpans.
    static void OldSpans(long ax, long ay, long bx, long by, long cx, long cy, int width, int height, int[] ss, int[] se, out int top, out int rows)
    {
        long minY = Math.Min(ay, Math.Min(by, cy)), maxY = Math.Max(ay, Math.Max(by, cy));
        top = (int)((minY + 15) >> 4);
        if (top < 0) top = 0;
        int bottom = (int)((maxY + 15) >> 4);
        if (bottom > height) bottom = height;
        rows = 0;
        const double sampleOffset = (0.5 - PX86.PS2Emulator.GS.Vulkan.VkHardwareRenderer.NativePixelCenterOffset) * 16.0;
        double sab = ay != by ? (double)(bx - ax) / (by - ay) : 0.0;
        double sbc = by != cy ? (double)(cx - bx) / (cy - by) : 0.0;
        double sca = cy != ay ? (double)(ax - cx) / (ay - cy) : 0.0;
        long abLo = Math.Min(ay, by), abHi = Math.Max(ay, by);
        long bcLo = Math.Min(by, cy), bcHi = Math.Max(by, cy);
        long caLo = Math.Min(cy, ay), caHi = Math.Max(cy, ay);
        for (int py = top; py < bottom; py++)
        {
            double yc = ((long)py << 4) + sampleOffset;
            double lo = double.MaxValue, hi = double.MinValue;
            int crossings = 0;
            if (ay != by && abLo <= yc && yc <= abHi) { double x = ax + sab * (yc - ay); if (x < lo) lo = x; if (x > hi) hi = x; crossings++; }
            if (by != cy && bcLo <= yc && yc <= bcHi) { double x = bx + sbc * (yc - by); if (x < lo) lo = x; if (x > hi) hi = x; crossings++; }
            if (cy != ay && caLo <= yc && yc <= caHi) { double x = cx + sca * (yc - cy); if (x < lo) lo = x; if (x > hi) hi = x; crossings++; }
            int start = 0, end = 0;
            if (crossings >= 2)
            {
                start = (int)Math.Ceiling((lo - sampleOffset) / 16.0 - 1e-9);
                end = (int)Math.Floor((hi - sampleOffset) / 16.0 + 1e-9) + 1;
                if (start < 0) start = 0;
                if (end > width) end = width;
                if (end < start) end = start;
            }
            ss[rows] = start; se[rows] = end; rows++;
        }
    }

    static int WaveSpans()
    {
        var rng = new Random(1);
        int[] os = new int[8192], oe = new int[8192], ns = new int[8192], ne = new int[8192];
        long rowsSeen = 0, dropped = 0, wider = 0, rowCount = 0;
        for (int t = 0; t < 40_000_000; t++)
        {
            int range = (t & 3) == 0 ? 4096 * 16 : (t & 3) == 1 ? 200 : (t & 3) == 2 ? 2000 : 6000;
            int bx0 = rng.Next(-400, 8000), by0 = rng.Next(-400, 8000);
            int ax = bx0 + rng.Next(range), ay = by0 + rng.Next(range), bx = bx0 + rng.Next(range), by = by0 + rng.Next(range), cx = bx0 + rng.Next(range), cy = by0 + rng.Next(range);
            if ((t & 15) == 7) { by = ay; }            // flat edges
            if ((t & 15) == 9) { cy = by; }
            if ((t & 63) == 11) { by = ay; cy = ay; }
            if ((t & 31) == 13) { ay &= ~15; by &= ~15; cy &= ~15; ay += 8; by += 8; cy += 8; } // on row centres
            OldSpans(ax, ay, bx, by, cx, cy, 2048, 2048, os, oe, out int ot, out int or);
            PX86.PS2Emulator.GS.Vulkan.VkHardwareRenderer.TriangleWaveSpans(ax, ay, bx, by, cx, cy, 2048, 2048, ns, ne, out int nt, out int nr);
            if (ot != nt || or != nr) { Console.WriteLine($"row range differs: {ax},{ay} {bx},{by} {cx},{cy}: {ot}+{or} / {nt}+{nr}"); return 1; }
            rowCount += or;
            for (int r = 0; r < or; r++)
            {
                if (oe[r] <= os[r]) continue;
                rowsSeen++;
                if (ne[r] <= ns[r] || ns[r] > os[r] || ne[r] < oe[r])
                {
                    if (dropped++ < 12) Console.WriteLine($"DROPPED tri {ax},{ay} {bx},{by} {cx},{cy} row {ot + r}: old {os[r]}..{oe[r]} new {ns[r]}..{ne[r]}");
                }
                else if (ns[r] != os[r] || ne[r] != oe[r])
                    wider++;
            }
        }
        Console.WriteLine($"{rowsSeen} spans, {dropped} dropped a pixel, {wider} wider than the old ones");
        return dropped == 0 ? 0 : 1;
    }

    static int Main(string[] args)
    {
        if (args[0] == "--shaders")
        {
            foreach (string defs in new[] { "#version 450" + (char)10 + "#define GS_DUAL_SOURCE", "#version 450" })
            {
                Console.WriteLine($"vert {PX86.PS2Emulator.GS.Vulkan.ShadercNative.Compile(PX86.PS2Emulator.GS.Vulkan.VkShaders.TfxVert, "tfx.vert", PX86.PS2Emulator.GS.Vulkan.VkShaderKind.Vertex).Length}");
                Console.WriteLine($"frag {PX86.PS2Emulator.GS.Vulkan.ShadercNative.Compile(PX86.PS2Emulator.GS.Vulkan.VkShaders.TfxFrag.Replace("#version 450", defs, StringComparison.Ordinal), "tfx.frag", PX86.PS2Emulator.GS.Vulkan.VkShaderKind.Fragment).Length}");
                Console.WriteLine($"fast {PX86.PS2Emulator.GS.Vulkan.ShadercNative.Compile(PX86.PS2Emulator.GS.Vulkan.VkShaders.TfxFragFast.Replace("#version 450", defs, StringComparison.Ordinal), "tfx_fast.frag", PX86.PS2Emulator.GS.Vulkan.VkShaderKind.Fragment).Length}");
            }
            return 0;
        }
        // --front <outdir>: the emitted GS front-end kernels' bytes (PACKED, A+D), for offline reading.
        if (args[0] == "--mmi")
            return MmiDiff.Run();
        if (args[0] == "--vuclamp")
            return ClampDiff.Run();
        if (args[0] == "--ftoi")
            return FtoiDiff.Run();
        if (args[0] == "--adpcm")
            return AdpcmDiff.Run(args.Length > 1 ? int.Parse(args[1]) : 200000);
        if (args[0] == "--invtest")
            return InvTest.Main(args.Length > 1 ? int.Parse(args[1]) : 1);
        if (args[0] == "--front")
        {
            var t = typeof(PX86.PS2Emulator.GS.PS2Vulkan);
            var bf = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            t.GetMethod("EnsurePackedKernel", bf).Invoke(null, null);
            foreach (string name in new[] { "PackedKernel", "AdKernel" })
            {
                object v = t.GetField(name, bf).GetValue(null);
                IntPtr ptr = v is IntPtr ip ? ip : v is UIntPtr up ? (IntPtr)(long)(ulong)up : (IntPtr)System.Reflection.Pointer.Unbox(v);
                byte[] bytes = new byte[0x6000];
                Marshal.Copy(ptr, bytes, 0, bytes.Length);
                File.WriteAllBytes(Path.Combine(args[1], name + ".bin"), bytes);
                Console.WriteLine($"{name} at 0x{(long)ptr:X}");
            }
            return 0;
        }
        if (args[0] == "--mark")
            return ExtraDiff.Mark();
        if (args[0] == "--strip")
            return StripDiff.Run();
        if (args[0] == "--wave")
            return WaveSpans();
        string dir = args[0];
        // <dir> vu0 <spacing>: the same synthetic comparison on VU0.
        if (args[1] == "vu0")
        {
            ee = (EE)RuntimeHelpers.GetUninitializedObject(typeof(EE));
            ee.runState = (EE.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(EE.RuntimeState));
            ee.CPr = (uint*)NativeMemory.AllocZeroed(64 * sizeof(uint));
            ee.GPr = (EE.Register128*)NativeMemory.AllocZeroed(33 * 16);
            return Vu0Run.Main(dir, int.Parse(args[2]), ee);
        }
        if (args[1] == "vu0spin")
        {
            ee = (EE)RuntimeHelpers.GetUninitializedObject(typeof(EE));
            ee.runState = (EE.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(EE.RuntimeState));
            ee.CPr = (uint*)NativeMemory.AllocZeroed(64 * sizeof(uint));
            ee.GPr = (EE.Register128*)NativeMemory.AllocZeroed(33 * 16);
            if (args.Length > 4) Vu0Run.startVi3 = int.Parse(args[4]);
            if (args.Length > 5) Vu0Run.startVi1 = int.Parse(args[5]);
            return Vu0Run.Spin(dir, Convert.ToInt32(args[2], 16), long.Parse(args[3]), ee);
        }
        // <dir> vu0ee <pc hex> <transfers>: an EE transfer schedule against real VU0 code.
        if (args[1] == "vu0ee")
        {
            ee = (EE)RuntimeHelpers.GetUninitializedObject(typeof(EE));
            ee.runState = (EE.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(EE.RuntimeState));
            ee.CPr = (uint*)NativeMemory.AllocZeroed(64 * sizeof(uint));
            ee.GPr = (EE.Register128*)NativeMemory.AllocZeroed(33 * 16);
            return Vu0Run.EeDiff(dir, Convert.ToInt32(args[2], 16), int.Parse(args[3]), ee);
        }
        // <dir> syn <spacing>: a synthetic Q/P loop (Synthetic.cs) instead of the dump's code.
        // <dir> kicksyn <variant> [cap] [--slow]: SynKick's XGKICK workload, drain fast path A/B.
        if (args[1] == "kicksyn")
        {
            if (Environment.GetCommandLineArgs().Contains("--veh")) Veh.Install();
            VU1_JITx86.XgkickAdmissionCache = !Environment.GetCommandLineArgs().Contains("--slow");
            pc = 0;
            code = SynKick.Code(int.Parse(args[2]));
            uint[] sd = SynKick.Data();
            data = new byte[sd.Length * 4];
            Buffer.BlockCopy(sd, 0, data, 0, data.Length);
            regs = File.ReadAllBytes(Path.Combine(dir, "vu1_regs.bin"));
            ee = (EE)RuntimeHelpers.GetUninitializedObject(typeof(EE));
            ee.runState = (EE.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(EE.RuntimeState));
            ee.CPr = (uint*)NativeMemory.AllocZeroed(64 * sizeof(uint));
            ee.GPr = (EE.Register128*)NativeMemory.AllocZeroed(33 * 16);
            vu = new VU1();
            vu.Init(ref ee);
            return KickDiff(args.Length > 3 && !args[3].StartsWith("--") ? long.Parse(args[3]) : 2_000_000);
        }
        bool synthetic = args[1] == "syn";
        pc = synthetic ? 0 : Convert.ToInt32(args[1], 16);
        long cap = args.Length > 3 ? long.Parse(args[3]) : 2_000_000;
        code = synthetic ? Synthetic.Build(int.Parse(args[2])) : File.ReadAllBytes(Path.Combine(dir, "vu1_code.bin"));
        if (synthetic)
            File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "vu1v2diff_synthetic.bin"), code);
        data = File.ReadAllBytes(Path.Combine(dir, "vu1_data.bin"));
        regs = File.ReadAllBytes(Path.Combine(dir, "vu1_regs.bin"));
        // XGKICK (lower 0x800006FC | IS << 11) -> NOP (0x8000033C), the same in every run.
        int kicks = 0;
        bool kickMode = Environment.GetCommandLineArgs().Contains("--kick");
        for (int a = 0; !kickMode && a + 8 <= code.Length; a += 8)
        {
            uint upper = BitConverter.ToUInt32(code, a + 4), lower = BitConverter.ToUInt32(code, a);
            if ((upper & 0x80000000u) == 0 && (lower & 0xFFE007FFu) == 0x800006FCu)
            {
                BitConverter.GetBytes(0x8000033Cu).CopyTo(code, a);
                kicks++;
            }
        }
        Console.WriteLine($"program @0x{pc:X4}; {kicks} XGKICKs made NOPs");

        ee = (EE)RuntimeHelpers.GetUninitializedObject(typeof(EE));
        ee.runState = (EE.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(EE.RuntimeState));
        ee.CPr = (uint*)NativeMemory.AllocZeroed(64 * sizeof(uint));
        ee.GPr = (EE.Register128*)NativeMemory.AllocZeroed(33 * 16);
        if (kickMode)
            VU1_JITx86.XgkickAdmissionCache = !Environment.GetCommandLineArgs().Contains("--slow");
        vu = new VU1();
        vu.Init(ref ee);
        if (kickMode)
            return KickDiff(cap);

        uint[] slices = { 4096, 2048, 997, 256, 61, 16, 7, 3, 1 };
        // --gates: one VU cycle per call; at each stop, does the run-time FMAC pipe equal
        // what the fast copy assumes for the pair about to run? (A miss keeps it live.)
        if (Environment.GetCommandLineArgs().Contains("--gates"))
        {
            PX86.PS2Emulator.Diagnostics.SmartV2FastPipes = new uint[2048 * 3];
            PX86.PS2Emulator.Diagnostics.SmartV2FastBest = new int[2048];
            compiled = false;
            gates = new Dictionary<int, (int Hit, int Miss, string Last)>();
            Run(1, cap, out long gr, out _);
            int hits = 0, misses = 0;
            foreach (var kv in gates.OrderBy(k => k.Key))
            {
                hits += kv.Value.Hit; misses += kv.Value.Miss;
                if (kv.Value.Miss != 0)
                    Console.WriteLine($"  0x{kv.Key * 8:X4}: hit {kv.Value.Hit} miss {kv.Value.Miss}  {kv.Value.Last}  from 0x{PX86.PS2Emulator.Diagnostics.SmartV2FastBest[kv.Key] * 8:X4}");
            }
            Console.WriteLine($"gates: {hits} hits, {misses} misses over {gr} cycles");
            return 0;
        }
        // --blocks: per-pair charging against block charging, ns per VU cycle at each slice.
        if (Environment.GetCommandLineArgs().Contains("--blocks"))
        {
            VU1_JITx86.SmartV2BudgetBlocks = true;
            compiled = false;
            Run(4096, cap, out _, out _);
            var refState = Run(4096, cap, out long refCycles, out _);
            Console.WriteLine($"reference: ran {refCycles} cycles");
            int differ = 0;
            foreach (bool blocks in new[] { true, false })
            {
                VU1_JITx86.SmartV2BudgetBlocks = blocks;
                compiled = false;
                Run(4096, cap, out _, out _);
                foreach (uint s in new uint[] { 4096, 512, 128, 64, 32, 16, 8 })
                {
                    double best = double.MaxValue;
                    for (int rep = 0; rep < 12; rep++) { Run(s, cap, out _, out double t); best = Math.Min(best, t); }
                    var got = Run(s, cap, out long ranHere, out _);
                    string diff = Compare(refState, got);
                    if (ranHere != refCycles) diff = $"cycles {ranHere}; " + diff;
                    if (diff.Length != 0) differ++;
                    Console.WriteLine($"  blocks {(blocks ? "ON " : "off")} slice {s,5}: {best:0.000} ns/VU cycle {(diff.Length == 0 ? "identical" : "DIFF " + diff)}");
                }
            }
            Console.WriteLine(differ == 0 ? "ALL IDENTICAL" : $"{differ} DIFFERENT");
            return differ == 0 ? 0 : 1;
        }
        // --stop: the emitted program stop against the managed one, on real microcode.
        if (Environment.GetCommandLineArgs().Contains("--stop"))
        {
            long* ctx = VU1_JITx86.StopContext;
            ctx[2] = (long)(ee.CPr + 9);
            if (Environment.GetCommandLineArgs().Contains("--probe")) { uint* wrong = (uint*)NativeMemory.AllocZeroed(16); *wrong = 0xFFFFFFFF; ctx[3] = (long)wrong; }
            byte[] refState = null, refRegs = null;
            int differ = 0;
            foreach (uint s in new uint[] { 4096, 256, 61, 16, 7, 3, 1 })
            {
                for (int mode = 0; mode < 2; mode++)
                {
                    ctx[4] = mode;
                    compiled = false;
                    Run(4096, cap, out _, out _);
                    ee.CPr[9] = 1234;
                    var got = Run(s, cap, out long ranHere, out _);
                    int size = sizeof(VU1.RuntimeState);
                    byte[] state = new byte[size];
                    new Span<byte>(vu.runState, size).CopyTo(state);
                    Console.WriteLine($"  mode {mode} ctx4 {ctx[4]} count {vu.runState->Count:X} vu0stat-probe {(ctx[3] != 0 ? *(uint*)ctx[3] : 0):X} stopcount {vu.runState->StopCount:X} valid {vu.runState->StopCountValid} sched3 {PX86.PS2Emulator.HWController.Vif.SchedulerNative[3]} ctx {(long)ctx:X}");
                    if (mode == 0) { refState = state; refRegs = got.Regs; continue; }
                    string diff = "";
                    for (int i = 0; i + 4 <= refRegs.Length; i += 4)
                        if (BitConverter.ToUInt32(refRegs, i) != BitConverter.ToUInt32(got.Regs, i)) diff += $"reg+0x{i:X} {BitConverter.ToUInt32(refRegs, i):X8}/{BitConverter.ToUInt32(got.Regs, i):X8} ";
                    for (int i = 0; i + 4 <= size; i += 4)
                        if (BitConverter.ToUInt32(refState, i) != BitConverter.ToUInt32(state, i)) diff += $"st+0x{i:X} {BitConverter.ToUInt32(refState, i):X8}/{BitConverter.ToUInt32(state, i):X8} ";
                    Console.WriteLine($"slice {s,5}: ran {ranHere} running {vu.Running} {(diff.Length == 0 ? "identical" : "DIFF " + diff)}");
                    if (diff.Length != 0) differ++;
                }
            }
            Console.WriteLine(differ == 0 ? "ALL IDENTICAL" : $"{differ} DIFFERENT");
            return differ == 0 ? 0 : 1;
        }
        if (Environment.GetCommandLineArgs().Contains("--code"))
        {
            PX86.PS2Emulator.Diagnostics.SmartV2FastPipes = new uint[2048 * 3];
            compiled = false;
            Run(4096, cap, out _, out _);
            int len = PX86.PS2Emulator.Diagnostics.SmartV2LastLength;
            byte[] img = new byte[len];
            Marshal.Copy(PX86.PS2Emulator.Diagnostics.SmartV2LastImage, img, 0, len);
            File.WriteAllBytes(Path.Combine(dir, "v2image.bin"), img);
            File.WriteAllLines(Path.Combine(dir, "v2pos.txt"), PX86.PS2Emulator.Diagnostics.SmartV2LastCodePos.Select(v => v.ToString()));
            File.WriteAllLines(Path.Combine(dir, "v2cold.txt"), PX86.PS2Emulator.Diagnostics.SmartV2LastColdPos.Select(v => v.ToString()));
            Console.WriteLine($"image {len} bytes base 0x{PX86.PS2Emulator.Diagnostics.SmartV2LastImage:X}");
            return 0;
        }
        if (trace)
        {
            compiled = false;
            Run(uint.Parse(Environment.GetCommandLineArgs()[^1]), cap, out long tr, out _);
            Console.WriteLine($"trace: ran {tr}");
            return 0;
        }
        // Reference: the original codegen (drain prediction off) at slice 4096. Every
        // configuration at every slice must match it to the cycle and the bit.
        VU1_JITx86.SmartV2PredictDrain = vec ? true : false; VU1_JITx86.SmartVectorInterlock = !vec;
        compiled = false;
        Run(4096, cap, out _, out _);   // compiles
        var reference = Run(4096, cap, out long refRan, out double refNs);
        Console.WriteLine($"reference (drain off) slice 4096: ran {refRan} cycles, running={vu.Running}, pc=0x{vu.v1registers->position * 4:X4}");
        // --tags: the GIFtags the program left in VU1 data memory (PACKED/REGLIST, with a vertex register).
        if (Environment.GetCommandLineArgs().Contains("--tags"))
        {
            uint[] m = reference.Item2;
            string[] rn = { "PRIM", "RGBAQ", "ST", "UV", "XYZF2", "XYZ2", "TEX0_1", "TEX0_2", "CLAMP_1", "CLAMP_2", "FOG", "11", "XYZF3", "XYZ3", "A+D", "NOP" };
            for (int q = 0; q < m.Length / 4; q++)
            {
                ulong lo = m[q * 4] | ((ulong)m[q * 4 + 1] << 32), hi = m[q * 4 + 2] | ((ulong)m[q * 4 + 3] << 32);
                uint nreg = (uint)(lo >> 60) & 0xF, flg = (uint)(lo >> 58) & 3;
                if (nreg == 0) nreg = 16;
                if (((lo >> 16) & 0x3FFFFFFFUL) != 0 || flg > 1 || (nreg < 16 && (hi >> (int)(4 * nreg)) != 0))
                    continue;
                var regs = new List<string>();
                bool vertex = false;
                for (int i = 0; i < nreg; i++) { uint r = (uint)(hi >> (4 * i)) & 0xF; regs.Add(rn[r]); vertex |= r == 4 || r == 5 || r == 12 || r == 13; }
                if (!vertex) continue;
                Console.WriteLine($"  tag @0x{q:X3}: flg {flg} pre {(lo >> 46) & 1} prim 0x{(lo >> 47) & 0x7FF:X} nloop {lo & 0x7FFF} eop {(lo >> 15) & 1} regs {string.Join(' ', regs)}");
            }
        }
        int bad = 0;
        foreach (bool drain in new[] { false, true })
        {
            if (vec) VU1_JITx86.SmartVectorInterlock = drain; else VU1_JITx86.SmartV2PredictDrain = drain;
            compiled = false;
            Run(4096, cap, out _, out _);   // compiles this configuration
            double best = double.MaxValue;
            for (int rep = 0; rep < 5; rep++) { Run(4096, cap, out _, out double t); best = Math.Min(best, t); }
            Console.WriteLine($"drain {(drain ? "ON " : "off")}: {best:0.000} ns/VU cycle at slice 4096 (best of 5)");
            foreach (uint s in slices)
            {
                var got = Run(s, cap, out long ran, out double ns);
                string diff = Compare(reference, got);
                if (ran != refRan) diff = $"cycles {ran} != {refRan}; " + diff;
                if (diff.Length != 0 || s == 4096 || s == 1)
                    Console.WriteLine($"  drain {(drain ? "ON " : "off")} slice {s,5}: ran {ran,9} {(diff.Length == 0 ? "IDENTICAL" : "DIFF " + diff)}");
                if (diff.Length != 0) bad++;
            }
        }
        Console.WriteLine(bad == 0 ? "ALL IDENTICAL" : $"{bad} DIFFERENT");
        return bad == 0 ? 0 : 1;
    }

    static (byte[] Regs, uint[] Data) Run(uint slice, long cap, out long ran, out double nsPerCycle)
    {
        Buffer.BlockCopy(code, 0, RAM.VU1_CODE, 0, Math.Min(code.Length, RAM.VU1_CODE.Length * 4));
        Array.Clear(RAM.VU1_DATA);
        Buffer.BlockCopy(data, 0, RAM.VU1_DATA, 0, Math.Min(data.Length, RAM.VU1_DATA.Length * 4));
        int regBytes = Math.Min(regs.Length, sizeof(VectorUnit_Registers));
        new Span<byte>(regs, 0, regBytes).CopyTo(new Span<byte>(vu.v1registers, regBytes));
        vu.v1registers->position = (uint)(pc >> 2);
        VU1.RuntimeState* st = vu.runState;
        st->Count = 0;
        st->QBusyCycles = 0; st->PBusyCycles = 0; st->PendingQValid = 0;
        st->XgkickEnabled = 0;
        vu.Running = true;
        VifMicroProgramCache cache = Vif.GetVu1MicroProgramCache(vu);
        if (!compiled)
        {
            cache.SmartV2ResetCatalog();
            compiled = true;
        }
        cache.SmartV2ProgramStart(vu.CodeMem, (pc >> 3) & 2047);
        ran = 0;
        var sw = Stopwatch.StartNew();
        int calls = 0;
        // The budget is what the EE has run past VU1, as in the emulator: each call owes
        // another slice, and what a call did not retire is still owed to the next.
        long owed = 0;
        while (vu.Running && ran < cap && calls++ < 50_000_000)
        {
            owed += slice;
            int r = vu.SmartV2RunX86Pairs((uint)owed);
            if (r > 0) { ran += r; owed -= r; }
            if (gates != null && vu.Running)
            {
                int pair = (int)(vu.v1registers->position >> 1) & 2047;
                uint[] fp = PX86.PS2Emulator.Diagnostics.SmartV2FastPipes;
                uint* rt = (uint*)&vu.v1registers->FmacPipe;
                bool same = rt[0] == fp[pair * 3] && rt[1] == fp[pair * 3 + 1] && rt[2] == fp[pair * 3 + 2];
                gates.TryGetValue(pair, out var g);
                gates[pair] = same ? (g.Hit + 1, g.Miss, g.Last) : (g.Hit, g.Miss + 1,
                    $"run-time {rt[0]:X8} {rt[1]:X8} {rt[2]:X8}  assumed {fp[pair * 3]:X8} {fp[pair * 3 + 1]:X8} {fp[pair * 3 + 2]:X8}");
            }
            if (trace && (calls <= 40 || traceAll))
                Console.WriteLine($"    call {calls}: r={r} running={vu.Running} pc=0x{vu.v1registers->position * 4:X4} exit={vu.runState->ExitReason} stalled={vu.Stalled}");
        }
        sw.Stop();
        nsPerCycle = sw.Elapsed.TotalMilliseconds * 1e6 / Math.Max(1, ran);
        byte[] outRegs = new byte[sizeof(VectorUnit_Registers)];
        new Span<byte>(vu.v1registers, outRegs.Length).CopyTo(outRegs);
        return (outRegs, (uint[])RAM.VU1_DATA.Clone());
    }

    internal static string Compare((byte[] Regs, uint[] Data) a, (byte[] Regs, uint[] Data) b)
    {
        var sb = new System.Text.StringBuilder();
        int dataDiffs = 0;
        for (int i = 0; i < a.Data.Length; i++)
            if (a.Data[i] != b.Data[i]) { if (dataDiffs++ < 4) sb.Append($"data[0x{i / 4:X3}.{"xyzw"[i & 3]}] {a.Data[i]:X8}/{b.Data[i]:X8}; "); }
        if (dataDiffs > 4) sb.Append($"(+{dataDiffs - 4} more data words); ");
        int regDiffs = 0;
        for (int i = 0; i + 4 <= a.Regs.Length; i += 4)
        {
            uint x = BitConverter.ToUInt32(a.Regs, i), y = BitConverter.ToUInt32(b.Regs, i);
            if (x != y) { if (regDiffs++ < 6) sb.Append($"reg+0x{i:X3} {x:X8}/{y:X8}; "); }
        }
        if (regDiffs > 6) sb.Append($"(+{regDiffs - 6} more reg words)");
        return sb.ToString();
    }
}
