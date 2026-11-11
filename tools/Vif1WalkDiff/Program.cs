using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using Vu1 = PX86.PS2Emulator.VU.VU1.VU1;
using Vu0 = PX86.PS2Emulator.VU.VU0.VU0;

// Differential for the emitted VIF1 MFIFO walk (VIFx86Walk). Each case lays a random chain
// of DMA tags (CNT/NEXT/REF/REFS/REFE/CALL/RET/END, IRQ/TIE, TTE on or off) into an MFIFO
// ring, its payloads and TTE words carrying one random VIF command stream (UNPACKs,
// MSCAL/MSCALF/MSCNT/FLUSHA, DIRECT, stalls...), then drains it twice from identical
// state: through DMAC channel 1's managed handler, and through the emitted walk (falling
// back to the handler where it declines or hands a tag back). Between the handler calls
// the same events happen in both: the producer catches up, VU1 stops, a stall is
// acknowledged. VU1's chain is a stub that finishes a program or leaves it running, so
// the parser's catch-up run is exercised. Every register, the VIF1 state block, VU1 data
// memory and state, the request, the DMAC native block and the GIF must agree.
unsafe class Program
{
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly string Bin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../PX86/bin/Debug/net10.0/"));

    static Vu1 vu1;
    static uint* eeCpr;
    static uint stubSalt;
    static long stubCalls;

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string file = Path.Combine(Bin, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
        return Run(args);
    }

    // VU1's chain: a program finishes inside the slice or stays running, by its clock.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    static int StubChain()
    {
        stubCalls++;
        Vu1.RuntimeState* rs = vu1.runState;
        if (((rs->Count ^ stubSalt) & 1) == 0)
        {
            rs->Running = 0;
            vu1.v1registers->VPU_STAT &= ~0x100u;
            Vif.NotifyVuMicroStopped(1);
        }
        rs->Count = eeCpr[9];
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(string[] args)
    {
        int caseCount = args.Length > 0 ? int.Parse(args[0]) : 5000;
        bool verbose = args.Contains("verbose");
        // chain: source chains (DMA_MODE_CHAIN off the MFIFO drain) through the chain walk.
        bool chainMode = args.Contains("chain");
        uint[] ee = RAM.EE, hwRegs = RAM.HW_REGS, vu1Data = RAM.VU1_DATA, spr = RAM.EE_SCRATCHPAD;
        hwRegs[0xE000 >> 2] = 1;

        var hw = (HWController)RuntimeHelpers.GetUninitializedObject(typeof(HWController));
        var vif = (Vif)Activator.CreateInstance(typeof(Vif), Any & ~BindingFlags.Static, null, [hw], null)!;
        typeof(HWController).GetField("vif", Any)!.SetValue(hw, vif);
        vu1 = (Vu1)RuntimeHelpers.GetUninitializedObject(typeof(Vu1));
        vu1.runState = (Vu1.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(Vu1.RuntimeState));
        vu1.DataMem = vu1Data;
        vu1.v1registers = (PX86.PS2Emulator.VU.VU1.VectorUnit_Registers*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers));
        typeof(Vif).GetField("linkedVu1", Any)!.SetValue(null, vu1);
        var vu0 = (Vu0)RuntimeHelpers.GetUninitializedObject(typeof(Vu0));
        vu0.runState = (Vu0.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(Vu0.RuntimeState));
        vu0.v0registers = (PX86.PS2Emulator.VU.VU0.VectorUnit_Registers*)NativeMemory.AllocZeroed((nuint)sizeof(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers));
        vu0.DataMem = RAM.VU0_DATA;
        typeof(Vif).GetField("linkedVu0", Any)!.SetValue(null, vu0);
        var eeCore = (PX86.PS2Emulator.EE.EE)RuntimeHelpers.GetUninitializedObject(typeof(PX86.PS2Emulator.EE.EE));
        eeCore.CPr = (uint*)NativeMemory.AllocZeroed(32 * 4);
        eeCpr = eeCore.CPr;
        typeof(HWController).GetField("ee", Any)!.SetValue(hw, eeCore);
        vu1.Cpu = eeCore;
        typeof(Vu0).GetField("instance", Any)!.SetValue(null, vu0);
        var gif = new Gif(hw);
        typeof(HWController).GetField("gif", Any)!.SetValue(hw, gif);
        var rows = (Vu1.SmartV2_IndexEntry*)NativeMemory.AllocZeroed(2048, (nuint)sizeof(Vu1.SmartV2_IndexEntry));
        for (int i = 0; i < 2048; i++) rows[i].Entry = (IntPtr)(0x1000 + i);
        vu1.SmartV2_Table = rows;
        Vif.SchedulerNative[2] = 3;
        Vif.SchedulerNative[0] = 1;
        *Vu1.SmartV2RunChainSlot = (nint)(delegate* unmanaged[Cdecl]<int>)&StubChain;
        var dmac = new Dmac(hw);
        typeof(HWController).GetField("dmac", Any)?.SetValue(hw, dmac);
        // Completion straight away (no scheduler in the fixture); the harness stops at it.
        ((bool[])typeof(Dmac).GetField("scheduledCompletion", Any)!.GetValue(dmac)!)[1] = false;

        Type unitType = typeof(Vif).GetNestedType("VifUnit", Any)!;
        object unit0 = typeof(Vif).GetField("vif0", Any)!.GetValue(vif)!;
        object unit1 = typeof(Vif).GetField("vif1", Any)!.GetValue(vif)!;
        FieldInfo runStateField = unitType.GetField("runState", Any)!;
        var state0 = (VifRuntimeState*)Pointer.Unbox(runStateField.GetValue(unit0)!);
        var state1 = (VifRuntimeState*)Pointer.Unbox(runStateField.GetValue(unit1)!);
        VIFx86.Initialize(vif, state0, state1, vu0.runState, vu1.runState);
        delegate* unmanaged<int> mfifoWalk = Dmac.Vif1WalkX86, chainWalk = Dmac.Vif1ChainWalkX86;
        delegate* unmanaged<int> walk = chainMode ? chainWalk : mfifoWalk;
        delegate* unmanaged<int> checkQueue = Vif.Vif1CheckQueueX86;
        if (walk == null)
        {
            Console.WriteLine("the walk was not built");
            return 2;
        }
        var handler = ((Dmac.ChannelHandler[])typeof(Dmac).GetField("handlers", Any)!.GetValue(dmac)!)[1];
        var active = (Dmac.ActiveRequestTable)typeof(Dmac).GetField("activeRequests", Any)!.GetValue(dmac)!;
        MethodInfo checkQueueCore = unitType.GetMethod("CheckQueueCore", Any)!;
        FieldInfo maskValid = unitType.GetField("maskTablesValid", Any)!;
        object microCache = typeof(Vif).GetMethod("GetVu1MicroProgramCache", Any)!.Invoke(null, [vu1])!;
        int* batchSlot = (int*)Pointer.Unbox(microCache.GetType().GetField("SmartV2BatchRegionSlot", Any)!.GetValue(microCache)!);
        var request = new Dmac.DmaRequest();

        const int StateBytes = 0x18000;
        int vuRunBytes = sizeof(Vu1.RuntimeState), vuRegBytes = sizeof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers);
        int gifBytes = sizeof(GifRuntimeState);
        byte[] baseState = new byte[StateBytes];
        Marshal.Copy((nint)state1, baseState, 0, StateBytes);
        ulong tablePtr = vu1.runState->SmartV2Table;

        // Everything a pass starts from, and what each pass leaves.
        byte[] sState = new byte[StateBytes], sVuRun = new byte[vuRunBytes], sVuReg = new byte[vuRegBytes], sReq = new byte[0x60], sDmac = new byte[0x100], sCpr = new byte[128];
        uint[] sHw = new uint[hwRegs.Length], sVuData = new uint[vu1Data.Length];
        var outs = new (byte[] State, byte[] VuRun, byte[] VuReg, byte[] Req, byte[] Dmac, byte[] Cpr, byte[] Gif, uint[] Hw, uint[] VuData, uint Vu0Stat, int Batch, List<(int, bool)> Results)[2];
        for (int p = 0; p < 2; p++)
            outs[p] = (new byte[StateBytes], new byte[vuRunBytes], new byte[vuRegBytes], new byte[0x60], new byte[0x100], new byte[128], new byte[gifBytes],
                new uint[hwRegs.Length], new uint[vu1Data.Length], 0, 0, new List<(int, bool)>());

        var rng = new Random(20261031);
        long[] codes = new long[4];
        int failures = 0;
        long rounds = 0, stubAtStart = 0;
        for (int c = 0; c < caseCount; c++)
        {
            // ---- the ring: tags laid in order, the VIF stream threaded through them ----
            uint ringBase = 0x200000u;
            uint ringSize = rng.Next(3) switch { 0 => 0x800u, 1 => 0x2000u, _ => 0x8000u };
            uint ringMask = ringSize - 16u;
            uint Wrap(uint a) => chainMode ? a & 0x1FFFFFF0u : ringBase + (a & ringMask);
            uint start = chainMode ? ringBase : ringBase + (uint)rng.Next((int)(ringSize / 16)) * 16u;
            List<uint> stream = BuildStream(rng);
            int si = 0;
            uint NextWord() => si < stream.Count ? stream[si++] : 0u;
            for (uint a = ringBase; a < ringBase + ringSize; a += 4) ee[a >> 2] = 0;
            bool tte = rng.Next(4) != 0;
            bool tie = rng.Next(3) == 0;
            int budgetQwords = (int)(ringSize / 16) - 2;
            uint cursor = start;
            uint plain = 0x300000u + (uint)rng.Next(64) * 16u;
            int tags = rng.Next(1, 14);
            int used = 0;
            bool callHeavy = rng.Next(8) == 0;
            // A fresh start with QWC != 0: the payload CHCR's tag describes goes first.
            uint initQwc = rng.Next(8) == 0 ? (uint)rng.Next(1, 6) : 0u;
            uint initId = rng.Next(2) == 0 ? 1u : 3u;
            uint initMadr = initId == 1 ? start : plain;
            for (uint q = 0; q < initQwc; q++)
                for (int w = 0; w < 4; w++)
                {
                    uint word = NextWord();
                    if (initId == 1) ee[(Wrap(start + q * 16u) >> 2) + w] = word;
                    else ee[((plain + q * 16u) >> 2) + w] = word;
                }
            if (initId == 1) { cursor = Wrap(start + initQwc * 16u); used += (int)initQwc; }
            else plain += initQwc * 16u;
            uint firstTag = cursor;
            for (int t = 0; t < tags; t++)
            {
                bool last = t == tags - 1;
                int pick = rng.Next(100);
                uint id = last ? (rng.Next(3) == 0 ? 0u : 7u)
                    : callHeavy && pick < 60 ? 5u
                    : pick < 45 ? 1u : pick < 55 ? 2u : pick < 65 ? 3u : pick < 70 ? 4u : pick < 76 ? 5u : pick < 81 ? 6u : pick < 84 ? 0u : pick < 88 ? 7u : 1u;
                uint qwc = (uint)rng.Next(0, 9);
                bool ringPayload = id is 1 or 2 or 5 or 6 or 7;
                if (used + 1 + (ringPayload ? (int)qwc : 0) > budgetQwords)
                {
                    id = 7; qwc = 0; ringPayload = true; last = true;
                }
                bool irq = rng.Next(12) == 0;
                uint addr = 0;
                bool sprPayload = false;
                if (!ringPayload)
                {
                    sprPayload = rng.Next(8) == 0;
                    addr = sprPayload ? 0x80000000u | ((uint)rng.Next(0x300) * 16u) : plain;
                    // Up to the end of unpopulated RAM and into the scratchpad window.
                    if (!sprPayload && rng.Next(16) == 0) { addr = 0x0FFFFFC0u; qwc = (uint)rng.Next(4, 9); }
                }
                else if (id is 2 or 5)
                    addr = Wrap(cursor + 16u + qwc * 16u);
                uint tag0 = qwc | (id << 28) | (irq ? 0x80000000u : 0u);
                ee[cursor >> 2] = tag0;
                ee[(cursor >> 2) + 1] = addr;
                ee[(cursor >> 2) + 2] = tte ? NextWord() : (uint)rng.Next();
                ee[(cursor >> 2) + 3] = tte ? NextWord() : (uint)rng.Next();
                used++;
                for (uint q = 0; q < qwc; q++)
                    for (int w = 0; w < 4; w++)
                    {
                        uint word = NextWord();
                        if (ringPayload) ee[(Wrap(cursor + 16u + q * 16u) >> 2) + w] = word;
                        else if (sprPayload) spr[(((addr & 0x3FF0u) + q * 16u) & 0x3FFFu) >> 2 | (uint)w] = word;
                        else if (addr + q * 16u < 0x02000000u) ee[((addr + q * 16u) >> 2) + w] = word;
                    }
                if (ringPayload) used += (int)qwc;
                else if (!sprPayload && addr < 0x02000000u) plain += qwc * 16u;
                cursor = Wrap(cursor + 16u + (ringPayload ? qwc * 16u : 0u));
                if (last || id is 0 or 7) break;
            }
            uint end = cursor;
            uint producer = rng.Next(3) == 0 ? Wrap(start + (uint)rng.Next(used + 1) * 16u) : end;

            // ---- registers, the request, VIF1, VU1 ----
            // Now and then DIR = 0 (a GS download: the walk declines it).
            uint chcr = 0x100u | (rng.Next(50) == 0 ? 0u : 1u) | (1u << 2) | (tte ? 0x40u : 0u) | (tie ? 0x80u : 0u);
            if (initQwc != 0) chcr |= initId << 28;
            hwRegs[0x9000 >> 2] = chcr; hwRegs[0x9010 >> 2] = initMadr; hwRegs[0x9020 >> 2] = initQwc; hwRegs[0x9030 >> 2] = firstTag;
            hwRegs[0x9040 >> 2] = 0; hwRegs[0x9050 >> 2] = 0;
            hwRegs[0xE040 >> 2] = ringMask; hwRegs[0xE050 >> 2] = ringBase; hwRegs[0xD010 >> 2] = producer;
            hwRegs[0xE010 >> 2] = 0;
            Dmac.Native->MfifoDrainChannel = chainMode ? -1 : 1;
            NativeMemory.Clear(request.N, 0x60);
            request.Sequence = 1; request.Channel = 1; request.Chcr = chcr; request.Tadr = firstTag; request.Started = true;
            Marshal.Copy(baseState, 0, (nint)state1, StateBytes);
            NativeMemory.Clear(vu1.runState, (nuint)vuRunBytes);
            vu1.runState->SmartV2Table = tablePtr;
            NativeMemory.Clear(vu1.v1registers, (nuint)vuRegBytes);
            eeCpr[9] = (uint)rng.Next();
            Vif.SchedulerNative[1] = (int)(eeCpr[9] - (uint)rng.Next(4096));
            vu1.runState->Running = rng.Next(3) == 0 ? 1 : 0;
            vu1.v1registers->VPU_STAT = vu1.runState->Running != 0 ? 0x100u : 0u;
            vu1.v1registers->position = (uint)rng.Next(0x1000);
            vu1.runState->Count = eeCpr[9];
            vu1.runState->StopCountValid = rng.Next(2);
            vu1.runState->StopCount = eeCpr[9] - (uint)rng.Next(8192);
            stubSalt = (uint)rng.Next();
            for (int i = 0; i < vu1Data.Length; i++) vu1Data[i] = (uint)rng.Next() ^ 0x5A5A0000u;
            int gifPending = rng.Next(5) == 0 ? 1 : 0;
            int[] events = new int[48];
            uint[] stopCounts = new uint[48];
            for (int i = 0; i < events.Length; i++) { events[i] = rng.Next(5); stopCounts[i] = eeCpr[9] - (uint)rng.Next(8192); }
            int sliceStart = Vif.SchedulerNative[1];

            Marshal.Copy((nint)state1, sState, 0, StateBytes);
            Marshal.Copy((nint)vu1.runState, sVuRun, 0, vuRunBytes);
            Marshal.Copy((nint)vu1.v1registers, sVuReg, 0, vuRegBytes);
            Marshal.Copy((nint)request.N, sReq, 0, 0x60);
            Marshal.Copy((nint)Dmac.Native, sDmac, 0, 0x100);
            Marshal.Copy((nint)eeCpr, sCpr, 0, 128);
            Array.Copy(hwRegs, sHw, hwRegs.Length);
            Array.Copy(vu1Data, sVuData, vu1Data.Length);
            stubAtStart = stubCalls;

            for (int pass = 0; pass < 2; pass++)
            {
                Marshal.Copy(sState, 0, (nint)state1, StateBytes);
                maskValid.SetValue(unit1, false);
                Marshal.Copy(sVuRun, 0, (nint)vu1.runState, vuRunBytes);
                Marshal.Copy(sVuReg, 0, (nint)vu1.v1registers, vuRegBytes);
                Marshal.Copy(sReq, 0, (nint)request.N, 0x60);
                Marshal.Copy(sDmac, 0, (nint)Dmac.Native, 0x100);
                Marshal.Copy(sCpr, 0, (nint)eeCpr, 128);
                Array.Copy(sVuData, vu1Data, vu1Data.Length);
                gif.Reset();
                Array.Copy(sHw, hwRegs, hwRegs.Length);
                gif.runState->PendingPath1Publications = gifPending;
                vu0.v0registers->VPU_STAT = 0;
                *batchSlot = -1;
                active[1] = request;
                Dmac.Vif1WalkX86 = pass == 0 ? null : mfifoWalk;
                Dmac.Vif1ChainWalkX86 = pass == 0 ? null : chainWalk;
                Vif.Vif1CheckQueueX86 = pass == 0 ? null : checkQueue;
                Vif.SchedulerNative[1] = sliceStart;
                var results = outs[pass].Results;
                results.Clear();
                for (int r = 0; r < events.Length && active[1] != null; r++)
                {
                    rounds += pass;
                    bool done;
                    int code = pass == 1 ? walk() : 0;
                    if (pass == 1) codes[code & 3]++;
                    ulong budget = ulong.MaxValue;
                    done = code == 2 || (code != 1 && handler(request, ref budget));
                    results.Add((r, done));
                    results.Add((1000 + r, false));
                    results[^1] = (StepHash(state1, request, vu1, hwRegs), false);
                    if (done)
                        break;
                    switch (events[r])
                    {
                        case 0:
                            hwRegs[0xD010 >> 2] = end;
                            break;
                        case 1:
                            if (vu1.runState->Running != 0)
                            {
                                vu1.runState->Running = 0;
                                vu1.v1registers->VPU_STAT &= ~0x100u;
                                vu1.runState->StopCount = stopCounts[r];
                                vu1.runState->StopCountValid = 1;
                                Vif.NotifyVuMicroStopped(1);
                                // Half the time the retained words go on at once; otherwise the
                                // next CheckQueue retries what VIF1 holds.
                                if ((stopCounts[r] & 1) == 0)
                                    results.Add((100 + r, (bool)checkQueueCore.Invoke(unit1, [false, int.MaxValue])!));
                            }
                            break;
                        case 4:
                            // The main loop's pass: CheckQueue, whose end may resume or
                            // complete the DMA.
                            vif.CheckQueue(2048u);
                            results.Add((400 + r, active[1] != null));
                            break;
                        case 2:
                            if (state1->StalledInterrupt != 0 || state1->StalledForceBreak != 0)
                            {
                                state1->StalledInterrupt = 0; state1->StalledForceBreak = 0;
                                results.Add((200 + r, (bool)checkQueueCore.Invoke(unit1, [false, int.MaxValue])!));
                            }
                            break;
                    }
                }
                var o = outs[pass];
                Marshal.Copy((nint)state1, o.State, 0, StateBytes);
                Marshal.Copy((nint)vu1.runState, o.VuRun, 0, vuRunBytes);
                Marshal.Copy((nint)vu1.v1registers, o.VuReg, 0, vuRegBytes);
                Marshal.Copy((nint)request.N, o.Req, 0, 0x60);
                Marshal.Copy((nint)Dmac.Native, o.Dmac, 0, 0x100);
                Marshal.Copy((nint)eeCpr, o.Cpr, 0, 128);
                Marshal.Copy((nint)gif.runState, o.Gif, 0, gifBytes);
                Array.Copy(hwRegs, o.Hw, hwRegs.Length);
                Array.Copy(vu1Data, o.VuData, vu1Data.Length);
                outs[pass] = o with { Vu0Stat = vu0.v0registers->VPU_STAT, Batch = *batchSlot };
            }
            Dmac.Vif1WalkX86 = mfifoWalk;
            Dmac.Vif1ChainWalkX86 = chainWalk;
            Vif.Vif1CheckQueueX86 = checkQueue;

            string diff = null;
            var m = outs[0]; var n = outs[1];
            for (int k = 0; k < Math.Max(m.Results.Count, n.Results.Count) && diff == null; k++)
                if (k >= m.Results.Count || k >= n.Results.Count || m.Results[k] != n.Results[k])
                    diff = $"step {k}: managed {(k < m.Results.Count ? m.Results[k].ToString() : "-")} native {(k < n.Results.Count ? n.Results[k].ToString() : "-")}";
            diff ??= Bytes("VIF1 state", m.State, n.State, (0x11000, 0x13000));
            diff ??= Bytes("VU1 runState", m.VuRun, n.VuRun);
            diff ??= Bytes("VU1 registers", m.VuReg, n.VuReg);
            diff ??= Bytes("request", m.Req, n.Req);
            // 0xDC..0xE4: the walk's hand-back tag and CHCR, read once by the handler it hands to.
            diff ??= Bytes("DMAC native", m.Dmac, n.Dmac, (0xDC, 0xE4));
            diff ??= Bytes("EE COP0", m.Cpr, n.Cpr);
            diff ??= Bytes("GIF state", m.Gif, n.Gif, (0x50, 0x68), (0xF8, 0x120));
            for (int i = 0; i < hwRegs.Length && diff == null; i++)
                if (m.Hw[i] != n.Hw[i]) diff = $"HW reg 0x{i * 4:X}: managed {m.Hw[i]:X8} native {n.Hw[i]:X8}";
            for (int i = 0; i < vu1Data.Length && diff == null; i++)
                if (m.VuData[i] != n.VuData[i]) diff = $"VU1 data word 0x{i:X}: managed {m.VuData[i]:X8} native {n.VuData[i]:X8}";
            if (diff == null && m.Vu0Stat != n.Vu0Stat) diff = $"VU0 VPU_STAT: managed {m.Vu0Stat:X} native {n.Vu0Stat:X}";
            if (diff == null && m.Batch != n.Batch) diff = $"smartV2 batch region: managed {m.Batch} native {n.Batch}";
            if (diff != null && failures++ < 8)
            {
                Console.WriteLine($"MISMATCH case {c}: {diff}");
                Console.WriteLine($"  ring 0x{ringBase:X}+0x{ringSize:X} start 0x{start:X} end 0x{end:X} producer 0x{producer:X} tte={tte} tie={tie} steps {m.Results.Count}/{n.Results.Count}");
                if (verbose)
                    for (uint a = start, k = 0; k < 24; a = Wrap(a + 16), k++)
                        Console.WriteLine($"    0x{a:X}: {ee[a >> 2]:X8} {ee[(a >> 2) + 1]:X8} {ee[(a >> 2) + 2]:X8} {ee[(a >> 2) + 3]:X8}");
            }
        }
        Console.WriteLine($"{caseCount} rings, {failures} mismatching; walk returns declined {codes[0]}, ran {codes[1]}, complete {codes[2]}, handed back {codes[3]}; chain stub runs {stubCalls}");
        long* wn = PX86.PS2Emulator.Diagnostics.WalkNative;
        Console.WriteLine($"walk counters: ran {wn[0]} declined {wn[1]} tag-handover {wn[2]} transfer-managed {wn[3]} transfer-continued {wn[4]} tte-managed {wn[5]} tte-continued {wn[6]} mfifo-empty {wn[7]} catch-up {wn[8]} (finished {wn[9]}) retained {wn[10]}");
        return failures == 0 ? 0 : 1;
    }

    // After every step: the unit's scalar state and retained words, the request, the DMAC
    // block (not the hand-back scratch), VU1, and the DMA / VIF / GIF registers.
    static int StepHash(VifRuntimeState* st, Dmac.DmaRequest request, Vu1 vu, uint[] hw)
    {
        uint h = 2166136261u;
        void Mix(byte* p, int n) { for (int i = 0; i < n; i++) h = (h ^ p[i]) * 16777619u; }
        Mix((byte*)st, 0x500);
        int count = st->DeferredInputCount;
        if (count > 0 && count <= 4096)
        {
            Mix((byte*)st + 0x13000, count * 4);
            Mix((byte*)st + 0x17000, count);
        }
        Mix((byte*)request.N, 0x60);
        Mix((byte*)Dmac.Native, 0xDC);
        Mix((byte*)vu.runState, sizeof(Vu1.RuntimeState));
        Mix((byte*)vu.v1registers, sizeof(PX86.PS2Emulator.VU.VU1.VectorUnit_Registers));
        fixed (uint* r = hw)
        {
            Mix((byte*)(r + (0x3000 >> 2)), 0x1000);
            Mix((byte*)(r + (0x9000 >> 2)), 0x60);
            Mix((byte*)(r + (0xD000 >> 2)), 0x30);
            Mix((byte*)(r + (0xE000 >> 2)), 0x60);
        }
        return (int)(h & 0x7FFFFFFF);
    }

    static string Bytes(string what, byte[] a, byte[] b, params (int From, int To)[] skip)
    {
        for (int i = 0; i < a.Length; i++)
        {
            bool skipped = false;
            foreach (var (from, to) in skip) if (i >= from && i < to) skipped = true;
            if (!skipped && a[i] != b[i])
                return $"{what} +0x{i:X}: managed {a[i]:X2} native {b[i]:X2}";
        }
        return null;
    }

    static uint cycle;

    // A VIF1 command stream (the generator of tools/VifParserDiff, with DIRECT and the
    // VU-synchronised commands).
    static List<uint> BuildStream(Random rng)
    {
        var w = new List<uint>();
        cycle = 0x0404;
        w.Add(0x01000404u);
        int commands = rng.Next(1, 30);
        for (int i = 0; i < commands; i++)
        {
            int pick = rng.Next(100);
            uint ibit = rng.Next(100) < 4 ? 0x80000000u : 0u;
            if (pick < 8)
            {
                (uint cl, uint wl) = rng.Next(5) switch { 0 => (1u, 1u), 1 => (4u, 2u), 2 => (2u, 4u), 3 => (16u, 16u), _ => (4u, 4u) };
                cycle = cl | (wl << 8);
                w.Add(ibit | 0x01000000u | cycle);
            }
            else if (pick < 12) w.Add(ibit | 0x05000000u | (uint)rng.Next(4));
            else if (pick < 15) { w.Add(ibit | 0x20000000u); w.Add((uint)rng.Next()); }
            else if (pick < 18) { w.Add(ibit | 0x30000000u); for (int k = 0; k < 4; k++) w.Add((uint)rng.Next()); }
            else if (pick < 21) w.Add(ibit | 0x03000000u | (uint)rng.Next(0x400));
            else if (pick < 24) w.Add(ibit | 0x02000000u | (uint)rng.Next(0x400));
            else if (pick < 26) w.Add(ibit | 0x04000000u | (uint)rng.Next(0x400));
            else if (pick < 30) w.Add(ibit | (uint)rng.Next(0x10000));
            else if (pick < 31) w.Add(0x08000000u);   // invalid: ER1
            else if (pick < 46)
            {
                uint[] sync = { 0x14, 0x15, 0x17, 0x13, 0x14, 0x17, 0x10, 0x11 };
                w.Add(ibit | (sync[rng.Next(sync.Length)] << 24) | (uint)rng.Next(0x10000));
            }
            else if (pick < 50)
            {
                // DIRECT with a small GIF packet (PACKED, one A+D).
                uint qw = (uint)rng.Next(1, 4);
                w.Add(0x50000000u | qw);
                w.Add(0x8000u | 0u); w.Add(0x10000000u); w.Add(0x0Eu); w.Add(0);
                for (uint q = 1; q < qw; q++) { w.Add((uint)rng.Next()); w.Add(0); w.Add(0x4Cu); w.Add(0); }
            }
            else
            {
                uint cmd;
                do cmd = 0x60u + (uint)rng.Next(0x20); while (cmd == 0x67u || cmd == 0x77u || cmd == 0x7Bu);
                if (rng.Next(4) != 0) cmd &= ~0x10u;
                uint num = (uint)rng.Next(1, 24);
                uint imm = (uint)rng.Next(0x400) | (rng.Next(2) == 0 ? 0x4000u : 0u) | (rng.Next(3) == 0 ? 0x8000u : 0u);
                w.Add(ibit | (cmd << 24) | (num << 16) | imm);
                int payload = Words(cmd, SourceVectors(num, cycle));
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
