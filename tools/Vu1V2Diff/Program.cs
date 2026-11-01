using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.VU.VU1;

// Vu1V2Diff <F10 dir with vu1_code.bin vu1_data.bin vu1_regs.bin> <pc hex> [cap cycles]
unsafe class P
{
    static VU1 vu;
    static EE ee;
    static byte[] code, data, regs;
    static int pc;
    static bool compiled;
    static bool trace = Environment.GetCommandLineArgs().Contains("--trace");

    static int Main(string[] args)
    {
        string dir = args[0];
        // <dir> syn <spacing>: a synthetic Q/P loop (Synthetic.cs) instead of the dump's code.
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
        for (int a = 0; a + 8 <= code.Length; a += 8)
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
        vu = new VU1();
        vu.Init(ref ee);

        uint[] slices = { 4096, 2048, 997, 256, 61, 16, 7, 3, 1 };
        if (trace)
        {
            compiled = false;
            Run(uint.Parse(Environment.GetCommandLineArgs()[^1]), cap, out long tr, out _);
            Console.WriteLine($"trace: ran {tr}");
            return 0;
        }
        // Reference: the original codegen (drain prediction off) at slice 4096. Every
        // configuration at every slice must match it to the cycle and the bit.
        VU1_JITx86.SmartV2PredictDrain = false;
        compiled = false;
        Run(4096, cap, out _, out _);   // compiles
        var reference = Run(4096, cap, out long refRan, out double refNs);
        Console.WriteLine($"reference (drain off) slice 4096: ran {refRan} cycles, running={vu.Running}, pc=0x{vu.v1registers->position * 4:X4}");
        int bad = 0;
        foreach (bool drain in new[] { false, true })
        {
            VU1_JITx86.SmartV2PredictDrain = drain;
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
            if (trace && calls <= 40)
                Console.WriteLine($"    call {calls}: r={r} running={vu.Running} pc=0x{vu.v1registers->position * 4:X4} exit={vu.runState->ExitReason} stalled={vu.Stalled}");
        }
        sw.Stop();
        nsPerCycle = sw.Elapsed.TotalMilliseconds * 1e6 / Math.Max(1, ran);
        byte[] outRegs = new byte[sizeof(VectorUnit_Registers)];
        new Span<byte>(vu.v1registers, outRegs.Length).CopyTo(outRegs);
        return (outRegs, (uint[])RAM.VU1_DATA.Clone());
    }

    static string Compare((byte[] Regs, uint[] Data) a, (byte[] Regs, uint[] Data) b)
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
