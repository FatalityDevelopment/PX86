using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Differential for the native VIF command parser (VIFx86Parser): every random VIF1 command
// stream runs twice through the real Vif.DmaVif1 from identical state -- once with the
// native parser unpublished (managed ProcessWord/ProcessCommand/DecodeAndWriteUnpack
// only), once with it. The unit's whole state block, VU1 data memory and the hardware
// register file must come out byte-identical, as must each transfer's result.
unsafe class Program
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    static readonly string Bin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../PX86/bin/Debug/net10.0/"));

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string file = Path.Combine(Bin, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        return Run(args);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(string[] args)
    {
        int caseCount = args.Length > 0 ? int.Parse(args[0]) : 20000;
        bool managedOnly = args.Contains("managed");
        bool trace = args.Contains("trace");
        Assembly asm = typeof(PX86.PS2Emulator.VU.VU1.VU1).Assembly;
        Type ramType = asm.GetType("PX86.PS2Emulator.Memory.RAM")!;
        uint[] ee = (uint[])ramType.GetField("EE", Any)!.GetValue(null)!;
        uint[] hwRegs = (uint[])ramType.GetField("HW_REGS", Any)!.GetValue(null)!;
        uint[] vu1Data = (uint[])ramType.GetField("VU1_DATA", Any)!.GetValue(null)!;
        hwRegs[0xE000 >> 2] = 1;

        Type vifType = asm.GetType("PX86.PS2Emulator.HWController.Vif")!;
        Type unitType = vifType.GetNestedType("VifUnit", Any)!;
        object hw = RuntimeHelpers.GetUninitializedObject(asm.GetType("PX86.PS2Emulator.HWController.HWController")!);
        object vif = Activator.CreateInstance(vifType, Any & ~BindingFlags.Static, null, [hw], null)!;
        hw.GetType().GetField("vif", Any)!.SetValue(hw, vif);

        var vu1 = (PX86.PS2Emulator.VU.VU1.VU1)RuntimeHelpers.GetUninitializedObject(typeof(PX86.PS2Emulator.VU.VU1.VU1));
        vu1.runState = (PX86.PS2Emulator.VU.VU1.VU1.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState));
        vu1.DataMem = vu1Data;
        vu1.v1registers = (PX86.PS2Emulator.VU.VU1.VectorUnit_Registers*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers));
        vifType.GetField("linkedVu1", Any)!.SetValue(null, vu1);
        uint[] vu0Data = (uint[])ramType.GetField("VU0_DATA", Any)!.GetValue(null)!;
        var vu0 = (PX86.PS2Emulator.VU.VU0.VU0)RuntimeHelpers.GetUninitializedObject(typeof(PX86.PS2Emulator.VU.VU0.VU0));
        vu0.runState = (PX86.PS2Emulator.VU.VU0.VU0.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState));
        vu0.v0registers = (PX86.PS2Emulator.VU.VU0.VectorUnit_Registers*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers));
        vu0.DataMem = vu0Data;
        vifType.GetField("linkedVu0", Any)!.SetValue(null, vu0);
        bool useVif0 = args.Contains("vif0");
        noVuSync = useVif0;

        object unit0 = vifType.GetField("vif0", Any)!.GetValue(vif)!;
        object unit1 = vifType.GetField("vif1", Any)!.GetValue(vif)!;
        FieldInfo runStateField = unitType.GetField("runState", Any)!;
        void* state0 = Pointer.Unbox(runStateField.GetValue(unit0)!);
        void* state1 = Pointer.Unbox(runStateField.GetValue(unit1)!);
        // What the VU-synchronised commands reach: an EE COUNT, VU0's VPU_STAT, a GIF, a
        // smartV2 table with every pair compiled (the managed fallback would compile), and
        // VU1 on smartV2.
        var eeCore = (PX86.PS2Emulator.EE.EE)RuntimeHelpers.GetUninitializedObject(typeof(PX86.PS2Emulator.EE.EE));
        eeCore.CPr = (uint*)NativeMemory.AllocZeroed(32 * 4);
        hw.GetType().GetField("ee", Any)!.SetValue(hw, eeCore);
        vu1.Cpu = eeCore;
        PX86.PS2Emulator.VU.VU0.VU0.instance = vu0;
        var gifUnit = Activator.CreateInstance(asm.GetType("PX86.PS2Emulator.HWController.Gif")!, Any & ~BindingFlags.Static, null, [hw], null)!;
        hw.GetType().GetField("gif", Any)!.SetValue(hw, gifUnit);
        var rows = (PX86.PS2Emulator.VU.VU1.VU1.SmartV2_IndexEntry*)NativeMemory.AllocZeroed(2048, (nuint)sizeof(PX86.PS2Emulator.VU.VU1.VU1.SmartV2_IndexEntry));
        for (int i = 0; i < 2048; i++) rows[i].Entry = (IntPtr)(0x1000 + i);
        vu1.SmartV2_Table = rows;
        int* schedulerNative = (int*)Pointer.Unbox(vifType.GetField("SchedulerNative", Any)!.GetValue(null)!);
        schedulerNative[2] = 3;
        int* gifState = (int*)Pointer.Unbox(gifUnit.GetType().GetField("runState", Any)!.GetValue(gifUnit)!);
        object microCache = vifType.GetMethod("GetVu1MicroProgramCache", Any)!.Invoke(null, [vu1])!;
        int* batchSlot = (int*)Pointer.Unbox(microCache.GetType().GetField("SmartV2BatchRegionSlot", Any)!.GetValue(microCache)!);
        MethodInfo gifReset = gifUnit.GetType().GetMethod("Reset", Any, Type.EmptyTypes)!;
        MethodInfo notifyStopped = unitType.GetMethod("NotifyVuMicroStopped", Any)!;
        Type vifX86 = asm.GetType("PX86.PS2Emulator.HWController.VIFx86")!;
        vifX86.GetMethod("Initialize", Any)!.Invoke(null,
            [vif, Pointer.Box(state0, runStateField.FieldType), Pointer.Box(state1, runStateField.FieldType),
             Pointer.Box(vu0.runState, typeof(void*)), Pointer.Box(vu1.runState, typeof(void*))]);
        if (useVif0)
        {
            unit1 = unit0;
            state1 = state0;
            vu1Data = vu0Data;
        }

        FieldInfo parserField = unitType.GetField("parseCommandsX86", Any)!;
        FieldInfo openUnpackField = unitType.GetField("parseOpenUnpackX86", Any)!;
        FieldInfo maskValid = unitType.GetField("maskTablesValid", Any)!;
        object parser = parserField.GetValue(unit1)!;
        object openUnpack = openUnpackField.GetValue(unit1)!;
        bool vuSync = (bool)vifX86.GetNestedType("VuSyncContext", Any)!.GetField("Available", Any)!.GetValue(null)!;
        Console.WriteLine($"native VU-sync commands {(vuSync ? "emitted" : "NOT emitted")}");
        if (parser == null || (parser is IntPtr ip && ip == IntPtr.Zero))
        {
            Console.WriteLine("native parser was not published");
            return 2;
        }
        object noParser = parser is IntPtr ? (object)IntPtr.Zero : null;
        MethodInfo dmaVif1 = vifType.GetMethod(useVif0 ? "DmaVif0" : "DmaVif1", Any)!;
        if (args.Contains("own"))
        {
            // Straight calls into the native parser: how much of each stream it takes.
            var run = (delegate* unmanaged<uint*, int, int, int, byte*, int>)(IntPtr)parser;
            var orng = new Random(7);
            newKinds = args.Contains("kinds");
        fillCycles = args.Contains("fill");
            geometryOnly = args.Contains("geometry");
            long total = 0, taken = 0;
            byte[] fresh = new byte[0x18000];
            Marshal.Copy((nint)state1, fresh, 0, fresh.Length);
            for (int c = 0; c < 2000; c++)
            {
                List<uint> sw = BuildStream(orng);
                Marshal.Copy(fresh, 0, (nint)state1, fresh.Length);
                fixed (uint* src = sw.ToArray())
                {
                    int got = run(src, 0, sw.Count, 0, null);
                    total += sw.Count; taken += got;
                    if (got < sw.Count && c < 5)
                        Console.WriteLine($"stopped at word {got}/{sw.Count}: {sw[got]:X8} cycle={cycle:X4} mode={mode}");
                }
            }
            Console.WriteLine($"native parser took {taken}/{total} words ({100.0 * taken / total:F1}%)");
            return 0;
        }
        MethodInfo lastAccepted = vifType.GetMethod("LastDmaAcceptedQwc", Any)!;
        MethodInfo tagWords = vifType.GetMethod("DmaVifTagWords", Any)!;
        bool tte = args.Contains("tte");
        MethodInfo checkQueueCore = unitType.GetMethod("CheckQueueCore", Any)!;
        const int StateBytes = 0x18000;

        byte[] baseState = new byte[StateBytes];
        Marshal.Copy((nint)state1, baseState, 0, StateBytes);
        byte[] snapState = new byte[StateBytes], managedState = new byte[StateBytes], nativeState = new byte[StateBytes];
        uint[] startData = new uint[vu1Data.Length], managedData = new uint[vu1Data.Length];
        uint[] startRegs = new uint[hwRegs.Length], managedRegs = new uint[hwRegs.Length];

        var rng = new Random(20261018);
        long[] passTicks = new long[2];
        geometryOnly = args.Contains("geometry");
        newKinds = args.Contains("kinds");
        int failures = 0, nativeCommands = 0;
        const uint StreamBase = 0x100000;
        for (int c = 0; c < caseCount; c++)
        {
            List<uint> words = BuildStream(rng);
            // TTE layout: each DMA tag qword carries two stream words in its upper half,
            // then 1..8 payload qwords; segs holds (tag qword, payload qwords).
            var segs = new List<(int Tag, int Payload)>();
            if (tte)
            {
                var laid = new List<uint>();
                int p = 0;
                while (p < words.Count)
                {
                    int tagQ = laid.Count >> 2;
                    laid.Add(0x10000000u); laid.Add(0);
                    laid.Add(p < words.Count ? words[p++] : 0); laid.Add(p < words.Count ? words[p++] : 0);
                    int pq = 1 + rng.Next(8);
                    for (int k = 0; k < pq * 4; k++) laid.Add(p < words.Count ? words[p++] : 0);
                    segs.Add((tagQ, pq));
                }
                words = laid;
            }
            while ((words.Count & 3) != 0) words.Add(0);
            for (int i = 0; i < words.Count; i++) ee[(StreamBase >> 2) + i] = words[i];
            int qwc = words.Count >> 2;
            // Split into transfers at random qword boundaries.
            var cuts = new List<int> { 0 };
            int splits = rng.Next(4);
            for (int s = 0; s < splits; s++) cuts.Add(rng.Next(qwc));
            cuts.Add(qwc);
            cuts = cuts.Distinct().OrderBy(v => v).ToList();

            // A fresh unit each case, with random registers some commands read.
            Marshal.Copy(baseState, 0, (nint)state1, StateBytes);
            for (int i = 0; i < vu1Data.Length; i++) vu1Data[i] = (uint)rng.Next() ^ 0x5A5A0000u;
            Marshal.Copy((nint)state1, snapState, 0, StateBytes);
            Array.Copy(vu1Data, startData, vu1Data.Length);
            Array.Copy(hwRegs, startRegs, hwRegs.Length);
            // VU1 busy or idle at the start, PATH1 sometimes still owed a publication, and
            // after which transfers a running VU1 stops (its program finished).
            int vuRunBytes = sizeof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState), vuRegBytes = sizeof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers);
            ulong tablePtr = vu1.runState->SmartV2Table;
            NativeMemory.Clear(vu1.runState, (nuint)vuRunBytes);
            vu1.runState->SmartV2Table = tablePtr;
            NativeMemory.Clear(vu1.v1registers, (nuint)vuRegBytes);
            vu1.runState->Running = rng.Next(3) == 0 ? 1 : 0;
            vu1.v1registers->VPU_STAT = vu1.runState->Running != 0 ? 0x100u : 0u;
            vu1.v1registers->position = (uint)rng.Next(0x1000);
            eeCore.CPr[9] = (uint)rng.Next();
            // VU1 level with the EE, so the managed FLUSH's sync has nothing to run.
            vu1.runState->Count = eeCore.CPr[9];
            int gifPending = rng.Next(4) == 0 ? 1 : 0;
            bool[] stopAfter = new bool[256];
            uint[] stopCount = new uint[256];
            for (int i = 0; i < stopAfter.Length; i++) { stopAfter[i] = rng.Next(2) == 0; stopCount[i] = (uint)rng.Next(); }
            byte[] vuRunStart = new byte[vuRunBytes], vuRegStart = new byte[vuRegBytes];
            Marshal.Copy((nint)vu1.runState, vuRunStart, 0, vuRunBytes);
            Marshal.Copy((nint)vu1.v1registers, vuRegStart, 0, vuRegBytes);
            byte[] vuRunManaged = new byte[vuRunBytes], vuRegManaged = new byte[vuRegBytes];
            uint vu0StatManaged = 0; int batchManaged = 0;

            var results = new List<(bool, uint)>[2];
            for (int pass = 0; pass < 2; pass++)
            {
                Marshal.Copy(snapState, 0, (nint)state1, StateBytes);
                // The masked-UNPACK tables' cache key lives outside the state block.
                maskValid.SetValue(unit1, false);
                Array.Copy(startData, vu1Data, vu1Data.Length);
                Array.Copy(startRegs, hwRegs, hwRegs.Length);
                parserField.SetValue(unit1, pass == 0 || managedOnly ? noParser : parser);
                openUnpackField.SetValue(unit1, pass == 0 || managedOnly ? noParser : openUnpack);
                // A clean GIF each pass: what DIRECT and the paths leave in it is compared
                // through its register file.
                gifReset.Invoke(gifUnit, null);
                Marshal.Copy(vuRunStart, 0, (nint)vu1.runState, vuRunBytes);
                Marshal.Copy(vuRegStart, 0, (nint)vu1.v1registers, vuRegBytes);
                vu0.v0registers->VPU_STAT = 0;
                *batchSlot = -1;
                gifState[0x20 / 4] = gifPending;
                Array.Copy(startRegs, hwRegs, hwRegs.Length);
                if (trace) { Console.WriteLine($"case {c} pass {pass}: " + string.Join(" ", words.Take(24).Select(x => x.ToString("X8")))); Console.Out.Flush(); }
                results[pass] = new List<(bool, uint)>();
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int transfers = tte ? segs.Count * 2 : cuts.Count - 1;
                for (int k = 0; k < transfers; k++)
                {
                    bool done;
                    if (tte)
                    {
                        var (tagQ, pq) = segs[k >> 1];
                        uint tagAddr = StreamBase + (uint)tagQ * 16u;
                        done = (k & 1) == 0
                            ? (bool)tagWords.Invoke(vif, [useVif0 ? 0 : 1, ee[(tagAddr >> 2) + 2], ee[(tagAddr >> 2) + 3], tagAddr])!
                            : (bool)dmaVif1.Invoke(vif, [tagAddr + 16u, (uint)pq, 0x101u])!;
                    }
                    else
                    {
                        uint madr = StreamBase + (uint)cuts[k] * 16u;
                        uint chunk = (uint)(cuts[k + 1] - cuts[k]);
                        done = (bool)dmaVif1.Invoke(vif, [madr, chunk, 0x101u])!;
                    }
                    results[pass].Add((done, (uint)lastAccepted.Invoke(vif, [useVif0 ? 0 : 1])!));
                    // A running VU1 stops as a finished program does; VIF then retries what it held.
                    if (!useVif0 && stopAfter[k & 255] && vu1.runState->Running != 0)
                    {
                        vu1.runState->Running = 0;
                        vu1.v1registers->VPU_STAT &= ~0x100u;
                        vu1.runState->StopCount = stopCount[k & 255];
                        vu1.runState->StopCountValid = 1;
                        notifyStopped.Invoke(unit1, null);
                        bool drainedAfterStop = (bool)checkQueueCore.Invoke(unit1, [false, int.MaxValue])!;
                        results[pass].Add((drainedAfterStop, (uint)((int*)state1)[0x18 / 4]));
                    }
                    // An I-bit or ER1 stall retained the rest: acknowledge it and drain the
                    // retained words (the retained-input parser path).
                    for (int ack = 0; ack < 64; ack++)
                    {
                        int* st = (int*)state1;
                        if (st[0xCC / 4] == 0 && st[0xC8 / 4] == 0) break;
                        st[0xCC / 4] = 0; st[0xC8 / 4] = 0;
                        bool drained = (bool)checkQueueCore.Invoke(unit1, [false, int.MaxValue])!;
                        results[pass].Add((drained, (uint)st[0x18 / 4]));
                    }
                }
                passTicks[pass] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                if (pass == 0)
                {
                    Marshal.Copy((nint)vu1.runState, vuRunManaged, 0, vuRunBytes);
                    Marshal.Copy((nint)vu1.v1registers, vuRegManaged, 0, vuRegBytes);
                    vu0StatManaged = vu0.v0registers->VPU_STAT;
                    batchManaged = *batchSlot;
                    Marshal.Copy((nint)state1, managedState, 0, StateBytes);
                    Array.Copy(vu1Data, managedData, vu1Data.Length);
                    Array.Copy(hwRegs, managedRegs, hwRegs.Length);
                }
                else
                {
                    Marshal.Copy((nint)state1, nativeState, 0, StateBytes);
                }
            }
            parserField.SetValue(unit1, parser);
            openUnpackField.SetValue(unit1, openUnpack);

            string diff = null;
            for (int i = 0; i < vuRunBytes && diff == null; i++)
                if (vuRunManaged[i] != ((byte*)vu1.runState)[i])
                    diff = $"VU1 runState +0x{i:X}: managed {vuRunManaged[i]:X2} native {((byte*)vu1.runState)[i]:X2}";
            for (int i = 0; i < vuRegBytes && diff == null; i++)
                if (vuRegManaged[i] != ((byte*)vu1.v1registers)[i])
                    diff = $"VU1 registers +0x{i:X}: managed {vuRegManaged[i]:X2} native {((byte*)vu1.v1registers)[i]:X2}";
            if (diff == null && vu0StatManaged != vu0.v0registers->VPU_STAT)
                diff = $"VU0 VPU_STAT: managed {vu0StatManaged:X} native {vu0.v0registers->VPU_STAT:X}";
            if (diff == null && batchManaged != *batchSlot)
                diff = $"smartV2 batch region: managed {batchManaged} native {*batchSlot}";
            for (int k = 0; k < results[0].Count && diff == null; k++)
                if (results[0][k] != results[1][k])
                    diff = $"transfer {k}: managed {results[0][k]} native {results[1][k]}";
            for (int i = 0; i < StateBytes && diff == null; i += 4)
                // 0x11000..0x13000: UnpackWiden scratch and the masked-UNPACK blend tables,
                // a cache the managed fast paths fill (keyed by VifUnit fields outside the
                // block) -- not unit state.
                if ((i < 0x11000 || i >= 0x13000) &&
                    BitConverter.ToUInt32(managedState, i) != BitConverter.ToUInt32(nativeState, i))
                    diff = $"state +0x{i:X}: managed {BitConverter.ToUInt32(managedState, i):X8} native {BitConverter.ToUInt32(nativeState, i):X8}";
            for (int i = 0; i < vu1Data.Length && diff == null; i++)
                if (managedData[i] != vu1Data[i])
                    diff = $"VU1 data word 0x{i:X}: managed {managedData[i]:X8} native {vu1Data[i]:X8}";
            for (int i = 0; i < hwRegs.Length && diff == null; i++)
                if (managedRegs[i] != hwRegs[i])
                    diff = $"HW reg 0x{i * 4:X}: managed {managedRegs[i]:X8} native {hwRegs[i]:X8}";
            if (diff != null)
            {
                if (failures++ < 8)
                {
                    Console.WriteLine($"MISMATCH case {c}: {diff}");
                    Console.WriteLine("  stream: " + string.Join(" ", words.Take(48).Select(w => w.ToString("X8"))));
                    Console.WriteLine("  cuts: " + string.Join(",", cuts));
                }
            }
            nativeCommands += words.Count;
        }
        Console.WriteLine($"{caseCount} streams ({nativeCommands} words), {failures} mismatching");
        Console.WriteLine($"managed {passTicks[0] * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms, native {passTicks[1] * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms");
        return failures == 0 ? 0 : 1;
    }

    static bool geometryOnly;
    static bool newKinds;
    static bool fillCycles;
    static bool noVuSync;   // VIF0: no VU-synchronised commands (VU0 is not in the fixture)
    static uint cycle;
    static uint mode;

    static List<uint> BuildStream(Random rng)
    {
        var w = new List<uint>();
        cycle = 0x0404; mode = 0;
        w.Add(0x01000404u);
        int commands = rng.Next(1, 40);
        for (int i = 0; i < commands; i++)
        {
            int pick = rng.Next(100);
            uint ibit = rng.Next(100) < 6 ? 0x80000000u : 0u;
            if (fillCycles)
            {
                ibit = 0;
                if (pick < 10) { cycle = rng.Next(2) == 0 ? 0x0401u : 0x0204u; w.Add(0x01000000u | cycle); continue; }
                if (pick < 15) { w.Add(0x20000000u); w.Add((uint)rng.Next()); continue; }
                uint[] tf = { 0x70, 0x70, 0x70, 0x70, 0x78, 0x7F, 0x6E, 0x60 };
                uint tcmd = tf[rng.Next(tf.Length)];
                uint tnum = (uint)rng.Next(4, 32);
                w.Add((tcmd << 24) | (tnum << 16) | (uint)rng.Next(0x200));
                int tp = Words(tcmd, SourceVectors(tnum, cycle));
                for (int k = 0; k < tp; k++) w.Add((uint)rng.Next());
                continue;
            }
            if (newKinds)
            {
                ibit = 0;
                if (pick < 10) { cycle = rng.Next(2) == 0 ? 0x0204u : 0x0404u; w.Add(0x01000000u | cycle); continue; }
                if (pick < 20) { mode = (uint)rng.Next(3); w.Add(0x05000000u | mode); continue; }
                uint[] kfmts = { 0x68, 0x6C, 0x6C, 0x60, 0x65, 0x6D };
                uint kcmd = kfmts[rng.Next(kfmts.Length)];
                uint knum = (uint)rng.Next(4, 64);
                w.Add((kcmd << 24) | (knum << 16) | (uint)rng.Next(0x200));
                int kp = Words(kcmd, SourceVectors(knum, cycle));
                for (int k = 0; k < kp; k++) w.Add((uint)rng.Next());
                continue;
            }
            if (geometryOnly)
            {
                ibit = 0;
                if (pick < 15) { w.Add(0x05000000u); continue; }
                if (pick < 25) { w.Add(0x30000000u); for (int k = 0; k < 4; k++) w.Add((uint)rng.Next()); continue; }
                uint[] fmts = { 0x60, 0x61, 0x62, 0x64, 0x65, 0x66, 0x6C, 0x6D, 0x6E };
                uint gcmd = fmts[rng.Next(fmts.Length)];
                uint gnum = (uint)rng.Next(4, 64);
                w.Add((gcmd << 24) | (gnum << 16) | (uint)rng.Next(0x300));
                int gp = Words(gcmd, gnum);
                for (int k = 0; k < gp; k++) w.Add((uint)rng.Next());
                continue;
            }
            if (pick < 10)
            {
                (uint cl, uint wl) = rng.Next(6) switch { 0 => (1u, 1u), 1 => (4u, 2u), 2 => (2u, 4u), 3 => (16u, 16u), 4 => (0u, 0u), _ => (4u, 4u) };
                cycle = cl | (wl << 8);
                w.Add(ibit | 0x01000000u | cycle);
            }
            else if (pick < 16) { mode = (uint)rng.Next(4); w.Add(ibit | 0x05000000u | mode); }
            else if (pick < 20) { w.Add(ibit | 0x20000000u); w.Add((uint)rng.Next()); }
            else if (pick < 25) { w.Add(ibit | (rng.Next(2) == 0 ? 0x30000000u : 0x31000000u)); for (int k = 0; k < 4; k++) w.Add((uint)rng.Next()); }
            else if (pick < 28) w.Add(ibit | 0x03000000u | (uint)rng.Next(0x10000));
            else if (pick < 31) w.Add(ibit | 0x02000000u | (uint)rng.Next(0x10000));
            else if (pick < 33) w.Add(ibit | 0x04000000u | (uint)rng.Next(0x10000));
            else if (pick < 35) w.Add(ibit | 0x07000000u | (uint)rng.Next(0x10000));
            else if (pick < 40) w.Add(ibit | 0x00000000u | (uint)rng.Next(0x10000));
            else if (pick < 41) w.Add(0x08000000u);   // invalid: ER1
            else if (pick < 52 && !noVuSync)
            {
                // MSCAL, MSCALF, MSCNT, FLUSHA, and FLUSHE/FLUSH (which stay managed).
                uint[] sync = { 0x14, 0x15, 0x17, 0x13, 0x14, 0x17, 0x10, 0x11 };
                w.Add(ibit | (sync[rng.Next(sync.Length)] << 24) | (uint)rng.Next(0x10000));
            }
            else
            {
                uint cmd;
                do cmd = 0x60u + (uint)rng.Next(0x20); while (cmd == 0x67u || cmd == 0x77u || cmd == 0x7Bu);
                if (rng.Next(4) != 0) cmd &= ~0x10u;   // mostly unmasked
                uint num = rng.Next(20) == 0 ? 0u : (uint)rng.Next(1, 48);
                uint imm = (uint)rng.Next(0x400) | (rng.Next(2) == 0 ? 0x4000u : 0u) | (rng.Next(3) == 0 ? 0x8000u : 0u);
                w.Add(ibit | (cmd << 24) | (num << 16) | imm);
                uint vectors = num == 0 ? 256u : num;
                int payload = Words(cmd, SourceVectors(vectors, cycle));
                // Sometimes cut the stream short inside a payload.
                if (i == commands - 1 && rng.Next(4) == 0) payload = rng.Next(payload + 1);
                for (int k = 0; k < payload; k++) w.Add((uint)rng.Next());
            }
        }
        return w;
    }

    static uint SourceVectors(uint num, uint cyc)
    {
        uint cl = cyc & 0xFF, wl = (cyc >> 8) & 0xFF;
        if (wl == 0) wl = 256;
        if (wl <= cl) return num;
        uint mod = num % wl;
        return cl * (num / wl) + (mod < cl ? mod : cl);
    }

    static int Words(uint cmd, uint num)
    {
        uint vn = (cmd >> 2) & 3, vl = cmd & 3;
        int comps = (int)vn + 1;
        bool v45 = cmd == 0x6F || cmd == 0x7F;
        int bits = vl switch { 0 => 32, 1 => 16, 2 => 8, _ => v45 ? 16 : 32 };
        uint total = v45 ? num * 16u : num * (uint)comps * (uint)bits;
        return (int)((total + 31u) / 32u);
    }
}
