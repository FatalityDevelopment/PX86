using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.VU.VU1;

// GifPath1Diff: the emitted PATH1 publish against the managed route.
//
// Two fixtures, A and B, each a real Gif and a real PS2Vulkan (real front-end kernels,
// a renderer that is only its pointer slots), are built identically. Every case is a
// random XGKICK transfer -- PACKED (all-A+D, single register, batchable lists, lists the
// per-qword walker takes), REGLIST and IMAGE tags, PRE PRIM, NLOOP 0 tags, EOP, LABEL
// barriers -- split into random batches. A gets each batch through NativeXgkickPublish
// (the managed route); B gets it through the emitted publish. After every batch the two
// are compared: the GIF's saved state and its whole runtime block, the GIF register
// window, the GS state, the front-end block, the draw-cache flags, the vertex FIFO and
// the queued primitives. Between batches the gates the publish tests (rasterize, frame
// active, an IMAGE transfer in flight) are flipped on both alike, so the hand-overs run.
//
//   GifPath1Diff [cases] [seed]          default 20000 cases, seed 1
//   GifPath1Diff selftest                a sabotaged B must be caught
unsafe static class Program
{
    const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly string Bin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../PX86/bin/Debug/net10.0/"));

    sealed class Fixture
    {
        public string Name;
        public Gif Gif;
        public PS2Vulkan Gs;
        public VU1 Vu;
        public VU1.RuntimeState* VuState;
        public readonly uint[] Window = new uint[0xB0 / 4];
    }

    static bool kernelsBoth;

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
        bool selftest = args.Length > 0 && args[0] == "selftest";
        // kernels: A calls the emitted kernels too (the old comparison: routing only).
        kernelsBoth = args.Contains("kernels");
        int cases = !selftest && args.Length > 0 && args[0] != "bench" ? int.Parse(args[0]) : 20000;
        int seed = args.Length > 1 && args[0] != "bench" ? int.Parse(args[1]) : 1;

        // bench [nloop] [nreg-layout]: ns per XGKICK through the emitted publish, one typical
        // drawing kick (PACKED, PRIM preset TRISTRIP, ST/RGBAQ/XYZ2 per vertex) over and over.
        if (args.Length > 0 && args[0] == "bench")
        {
            if (args.Contains("off")) PS2Vulkan.SteadyStripEnabled = false;
            bool nopub = args.Contains("nopub");
            Fixture f = Build("bench");
            uint nloop = args.Length > 1 ? uint.Parse(args[1]) : 8;
            byte[] desc = args.Length > 2 && args[2] == "2" ? new byte[] { 0x1, 0x5 } : args.Length > 2 && args[2] == "f" ? new byte[] { 0x2, 0x1, 0x4 } : new byte[] { 0x2, 0x1, 0x5 };
            var q = new List<ulong>();
            ulong regList = 0;
            for (int i = 0; i < desc.Length; i++) regList |= (ulong)desc[i] << (i * 4);
            q.Add(Tag(nloop, true, false, 0, 0, desc.Length)); q.Add(regList);
            var r = new Random(3);
            for (int v = 0; v < nloop; v++)
                foreach (byte d in desc)
                {
                    if (d == 0x5 || d == 0x4) { q.Add((ulong)(0x8000 + r.Next(0x800)) | ((ulong)(0x8000 + r.Next(0x800)) << 32)); q.Add((ulong)(uint)r.Next()); }
                    else if (d == 0x2) { q.Add(0x3F0000003F000000UL); q.Add(0x3F800000UL); }
                    else { q.Add(0x0000008000800080UL); q.Add(0x3F80000000000080UL); }
                }
            int size = q.Count / 2;
            ulong* src = (ulong*)NativeMemory.AlignedAlloc((nuint)(size * 16), 16);
            for (int i = 0; i < q.Count; i++) src[i] = q[i];
            var publish = (delegate* unmanaged[Cdecl]<int, ulong*, void>)f.Gif.PublishPath1X86;
            Activate(f);
            double best = double.MaxValue;
            long primsPer = 0;
            for (int rep = 0; rep < 7; rep++)
            {
                const int Kicks = 200000;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int k = 0; k < Kicks; k++)
                {
                    Prepare(f, true, 4);
                    SetGates(f, true, true, false);
                    f.VuState->XgkickEndPacket = 1;
                    f.VuState->XgkickTransferable = size;
                    f.VuState->XgkickQwordsRemaining = size;
                    f.VuState->XgkickCountPending = 0;
                    if (!nopub) publish(size, src);
                }
                sw.Stop();
                primsPer = f.Gs.front->PendCount;
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1e6 / Kicks);
            }
            Console.WriteLine($"steady-state strip iterations: {*PX86.PS2Emulator.Diagnostics.SteadyStripIterations}");
            Console.WriteLine($"{size} qwords, {primsPer} primitives per kick: {best:0.0} ns per kick (best of 7, incl. fixture reset)");
            return 0;
        }
        Fixture a = Build("A");
        Fixture b = Build("B");
        if (b.Gif.PublishPath1X86 == null)
        {
            Console.WriteLine("FAIL: the emitted publish was not built");
            return 2;
        }
        Console.WriteLine($"emitted publish at 0x{(ulong)b.Gif.PublishPath1X86:X}");
        if (!Same(a, b, out string why))
        {
            Console.WriteLine("FAIL: fixtures differ before any input: " + why);
            return 2;
        }

        var rng = new Random(seed);
        long batches = 0, qwords = 0, prims = 0;
        long nativeBefore = PX86.PS2Emulator.Diagnostics.NativeXgkick[0];
        long handoversBefore = PX86.PS2Emulator.Diagnostics.Emu.XgkickNativeHandovers;
        for (int c = 0; c < cases; c++)
        {
            bool draw = rng.Next(4) == 0;
            ulong[] stream = draw ? DrawStream(rng) : Stream(rng);
            int n = stream.Length / 2;
            uint drawType = (uint)new[] { 0, 1, 2, 3, 4, 5, 6 }[rng.Next(7)];
            Prepare(a, draw, drawType); Prepare(b, draw, drawType);
            int pos = 0;
            int batch = 0;
            while (pos < n)
            {
                int size = Math.Min(n - pos, 1 + rng.Next(rng.Next(3) == 0 ? 4 : 32));
                bool last = pos + size == n;
                // The gates the publish tests, the same on both.
                // A drawing case keeps a drawable frame: a prepare would need a device.
                bool raster = draw || rng.Next(20) != 0, frame = draw || rng.Next(10) != 0, image = rng.Next(30) == 0;
                bool count = rng.Next(2) == 0;
                int endPacket = last ? 1 : rng.Next(8) == 0 ? 1 : 0;
                foreach (Fixture f in new[] { a, b })
                {
                    SetGates(f, raster, frame, image);
                    f.VuState->XgkickEndPacket = endPacket;
                    f.VuState->XgkickTransferable = size;
                    f.VuState->XgkickQwordsRemaining = last ? size : size + 1 + (pos & 3);
                    f.VuState->XgkickCountPending = count ? 1 : 0;
                }

                ulong* src = (ulong*)NativeMemory.AlignedAlloc((nuint)(size * 16), 16);
                for (int i = 0; i < size * 2; i++)
                    src[i] = stream[pos * 2 + i];

                Activate(a);
                // A runs the managed front end (RunPackedManaged): the emitted kernels B's
                // publish calls are then compared against it, not against themselves.
                var packedKernel = PS2Vulkan.PackedKernel; var adKernel = PS2Vulkan.AdKernel;
                if (!kernelsBoth) { PS2Vulkan.PackedKernel = null; PS2Vulkan.AdKernel = null; }
                ((delegate* unmanaged[Cdecl]<int, ulong*, void>)&VU1_JITx86.NativeXgkickPublish)(size, src);
                PS2Vulkan.PackedKernel = packedKernel; PS2Vulkan.AdKernel = adKernel;
                Save(a);
                Activate(b);
                // The selftest feeds B one qword short once: the comparison must see it.
                int bSize = selftest && c >= 7 && batch == 0 && size > 1 ? size - 1 : size;
                ((delegate* unmanaged[Cdecl]<int, ulong*, void>)b.Gif.PublishPath1X86)(bSize, src);
                Save(b);
                NativeMemory.AlignedFree(src);

                if (!Same(a, b, out why))
                {
                    if (selftest)
                    {
                        Console.WriteLine($"selftest PASS: sabotage caught at case {c} batch {batch}: {why}");
                        return 0;
                    }
                    Console.WriteLine($"FAIL case {c} (seed {seed}) batch {batch} at qword {pos} of {n}, {size} qwords: {why}");
                    Console.WriteLine($"  draw={draw} raster={raster} frame={frame} image={image}");
                    foreach (Fixture f in new[] { a, b })
                    {
                        PS2Vulkan.PrimitiveStream* ps = f.Gs.front->Ps;
                        Console.WriteLine($"  {f.Name}: FOG={f.Gs.front->Vr->FOG:X} PRIM={f.Gs.front->Vr->PRIM:X} count={ps->count} type={ps->type}");
                        Console.WriteLine($"     head {V(ps->head)}");
                        Console.WriteLine($"     tail {V(ps->tail)}");
                        Console.WriteLine($"     next {V(ps->next)}");
                        Console.WriteLine($"     run.V {V(f.Gs.front->Run->V)}");
                    }
                    DumpStream(stream, pos, size);
                    return 1;
                }
                pos += size;
                batch++;
                batches++;
                qwords += size;
            }
            prims += a.Gs.front->PendCount;
            if ((c + 1) % 2000 == 0)
                Console.WriteLine($"{c + 1} cases, {batches} batches, {qwords} qwords: identical");
        }
        if (selftest)
        {
            Console.WriteLine("selftest FAIL: the sabotage was not caught");
            return 1;
        }
        long native = PX86.PS2Emulator.Diagnostics.NativeXgkick[0] - nativeBefore;
        long handovers = PX86.PS2Emulator.Diagnostics.Emu.XgkickNativeHandovers - handoversBefore;
        Console.WriteLine($"steady-state strip iterations: {*PX86.PS2Emulator.Diagnostics.SteadyStripIterations}");
        Console.WriteLine($"PASS {cases} cases, {batches} batches, {qwords} qwords identical; " +
            $"the emitted publish took {native} batches whole and handed {handovers} back at a run boundary; {prims} primitives queued");
        return 0;
    }

    // ---------------------------------------------------------------- fixtures

    static Fixture Build(string name)
    {
        var f = new Fixture { Name = name };
        var hw = (HWController)RuntimeHelpers.GetUninitializedObject(typeof(HWController));
        f.Gif = new Gif(hw);

        var window = RuntimeHelpers.GetUninitializedObject(typeof(PX86.Window));
        var host = new PX86.GraphicsSystem((PX86.Window)window);
        f.Gs = new PS2Vulkan(host);
        // A renderer that is only the two slots the front end reads.
        var renderer = (PX86.PS2Emulator.GS.Vulkan.VkHardwareRenderer)RuntimeHelpers.GetUninitializedObject(
            typeof(PX86.PS2Emulator.GS.Vulkan.VkHardwareRenderer));
        SetField(renderer, "RenderTargetEpochPtr", Pointer.Box(NativeMemory.AllocZeroed(8), typeof(ulong*)));
        SetField(renderer, "ClutElideKeyPtr", Pointer.Box(NativeMemory.AllocZeroed(8), typeof(ulong*)));
        SetProperty(f.Gs, "vkRenderer", renderer);
        SetProperty(f.Gs, "vkFrameActive", true);

        f.VuState = (VU1.RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(VU1.RuntimeState));
        f.Vu = (VU1)RuntimeHelpers.GetUninitializedObject(typeof(VU1));
        f.Vu.runState = f.VuState;
        f.Gif.runState->Vu1State = (ulong)f.VuState;
        f.Gif.runState->GsFront = (ulong)f.Gs.front;
        // VIF1 not parked on the GIF: the publish's tail drops a VIF1 wake itself.
        f.Gif.runState->Vif1GifWait = (ulong)NativeMemory.AllocZeroed(4);
        Save(f);
        return f;
    }

    // Statics follow the fixture about to run, and its register window is put back.
    static void Activate(Fixture f)
    {
        Gif.instance = f.Gif;
        PS2Vulkan.instance = f.Gs;
        VU1.instance = f.Vu;
        typeof(VU1_JITx86).GetField("_vu", All)!.SetValue(null, f.Vu);
        *GIFx86.CurrentState = (ulong)f.Gif.runState;
        Array.Copy(f.Window, 0, RAM.HW_REGS, 0x3000 >> 2, f.Window.Length);
    }

    static void Save(Fixture f) => Array.Copy(RAM.HW_REGS, 0x3000 >> 2, f.Window, 0, f.Window.Length);

    static void Prepare(Fixture f, bool draw, uint drawType)
    {
        f.VuState->XgkickEnabled = 1;
        // Nothing queued survives a case: the batch is drained the way the worker would.
        f.Gs.front->PendCount = 0;
        PS2Vulkan.DrawCacheFlags* flags = f.Gs.front->Flags;
        if (draw)
        {
            // A drawable frame whose state is already applied: the kernels queue primitives
            // without leaving for a prepare.
            flags->DrawTargetDirty = false;
            flags->TexturedConfigDirty = false;
            flags->UntexturedConfigDirty = false;
            flags->HasAppliedConfig = true;
            flags->LastConfigWasUntextured = false;
            flags->SeenRenderTargetEpoch = *f.Gs.front->Epoch;
            f.Gs.front->Vr->PRIM = drawType;
            f.Gs.front->Vr->PRMODECONT = 1;
            f.Gs.front->Ps->Reset(drawType);
        }
    }

    static void SetGates(Fixture f, bool raster, bool frame, bool image)
    {
        f.Gs.front->RasterizeCurrentFrame = raster ? 1 : 0;
        f.Gs.front->VkFrameActive = frame ? 1 : 0;
        *f.Gs.front->ImageActive = image ? 1 : 0;
    }

    // ---------------------------------------------------------------- comparison

    static bool Same(Fixture a, Fixture b, out string why)
    {
        why = null;
        if (!Bytes(a.Gif.DumpState(), b.Gif.DumpState(), "Gif.DumpState", ref why)) return false;
        // The runtime block, less the per-instance addresses.
        if (!Block((byte*)a.Gif.runState, (byte*)b.Gif.runState, sizeof(GifRuntimeState),
            new[] { (0x50, 0x68), (0xF8, 0x120) }, "GifRuntimeState", typeof(GifRuntimeState), ref why)) return false;
        if (!Words(a.Window, b.Window, "GIF register window", ref why)) return false;
        if (!Bytes(GsState(a).DumpState(), GsState(b).DumpState(), "GSState.DumpState", ref why)) return false;
        if (!Block((byte*)GsState(a).VertexRegs, (byte*)GsState(b).VertexRegs, sizeof(PX86.PS2Emulator.GS.GSState.VertexRegisters),
            null, "VertexRegisters", typeof(PX86.PS2Emulator.GS.GSState.VertexRegisters), ref why)) return false;
        PS2Vulkan.GsFrontState* fa = a.Gs.front, fb = b.Gs.front;
        if (!Scalar(fa->PendCount, fb->PendCount, "PendCount", ref why)) return false;
        if (!Scalar(fa->LastPopulatedFrameBase, fb->LastPopulatedFrameBase, "LastPopulatedFrameBase", ref why)) return false;
        if (!Scalar(fa->FrameDirty, fb->FrameDirty, "FrameDirty", ref why)) return false;
        if (!Block((byte*)fa->Flags, (byte*)fb->Flags, sizeof(PS2Vulkan.DrawCacheFlags), null, "DrawCacheFlags", null, ref why)) return false;
        // The vertex FIFO and the queued primitives field by field: a vertex built in a C#
        // temporary carries whatever its padding held, which nothing reads.
        PS2Vulkan.PrimitiveStream* pa = fa->Ps, pb = fb->Ps;
        if (!Vertex(pa->head, pb->head, "FIFO head", ref why) || !Vertex(pa->tail, pb->tail, "FIFO tail", ref why) ||
            !Vertex(pa->next, pb->next, "FIFO next", ref why)) return false;
        if (pa->type != pb->type || pa->count != pb->count || pa->stripParity != pb->stripParity ||
            pa->fanPrimitiveCount != pb->fanPrimitiveCount || pa->restartHostIndexedCarry != pb->restartHostIndexedCarry)
        { why = $"FIFO type/count/parity/fan/restart {pa->type}/{pa->count}/{pa->stripParity}/{pa->fanPrimitiveCount}/{pa->restartHostIndexedCarry} vs {pb->type}/{pb->count}/{pb->stripParity}/{pb->fanPrimitiveCount}/{pb->restartHostIndexedCarry}"; return false; }

        for (int i = 0; i < fa->PendCount; i++)
        {
            // What the worker reads: a strip/fan continuation is its C alone.
            PS2Vulkan.VkPendingPrim* x = fa->PendItems + i, y = fb->PendItems + i;
            if (x->Kind != y->Kind || x->Odd != y->Odd || x->First != y->First)
            { why = $"queued primitive {i}: kind/odd/first {x->Kind}/{x->Odd}/{x->First} vs {y->Kind}/{y->Odd}/{y->First}"; return false; }
            bool continuation = (x->Kind == 4 || x->Kind == 5) && !x->First;
            if ((!continuation && (!Vertex(x->A, y->A, $"queued primitive {i} A", ref why) || !Vertex(x->B, y->B, $"queued primitive {i} B", ref why))) ||
                !Vertex(x->C, y->C, $"queued primitive {i} C", ref why)) return false;
        }
        var basesA = (HashSet<uint>)GetField(a.Gs, "populatedFrameBases");
        var basesB = (HashSet<uint>)GetField(b.Gs, "populatedFrameBases");
        if (!basesA.SetEquals(basesB)) { why = "populatedFrameBases"; return false; }
        if (!Fields(a.Gs, b.Gs, ref why)) return false;
        if (!Fields(a.Gif, b.Gif, ref why)) return false;
        return true;
    }

    static bool Vertex(in PX86.PS2Emulator.GS.GSVertex x, in PX86.PS2Emulator.GS.GSVertex y, string what, ref string why)
    {
        if (x.X == y.X && x.Y == y.Y && x.FixedX == y.FixedX && x.FixedY == y.FixedY && x.Z == y.Z && x.Color == y.Color &&
            x.Fog == y.Fog && BitConverter.SingleToInt32Bits(x.S) == BitConverter.SingleToInt32Bits(y.S) &&
            BitConverter.SingleToInt32Bits(x.T) == BitConverter.SingleToInt32Bits(y.T) &&
            BitConverter.SingleToInt32Bits(x.Q) == BitConverter.SingleToInt32Bits(y.Q) && x.U == y.U && x.V == y.V)
            return true;
        why = $"{what}: {V(x)} (managed) vs {V(y)} (emitted)";
        return false;
    }

    static string V(in PX86.PS2Emulator.GS.GSVertex v) =>
        $"X={v.X} Y={v.Y} Z={v.Z:X} C={v.Color:X8} Fog={v.Fog:X} S={v.S} T={v.T} Q={v.Q} U={v.U} V={v.V}";

    static bool RunBlock(PS2Vulkan.GsPackedRun* x, PS2Vulkan.GsPackedRun* y, ref string why)
    {
        foreach (FieldInfo f in typeof(PS2Vulkan.GsPackedRun).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (f.FieldType.IsPointer)
                continue;
            int o = (int)Marshal.OffsetOf<PS2Vulkan.GsPackedRun>(f.Name);
            int size = f.FieldType == typeof(PX86.PS2Emulator.GS.GSVertex) ? sizeof(PX86.PS2Emulator.GS.GSVertex) : Marshal.SizeOf(f.FieldType);
            for (int i = 0; i < size; i++)
                if (((byte*)x)[o + i] != ((byte*)y)[o + i])
                {
                    why = $"GsPackedRun.{f.Name}+{i}: {((byte*)x)[o + i]:X2} (managed) vs {((byte*)y)[o + i]:X2} (emitted)";
                    return false;
                }
        }
        return true;
    }

    static PX86.PS2Emulator.GS.GSState GsState(Fixture f) => (PX86.PS2Emulator.GS.GSState)GetField(f.Gs, "state");

    static bool Bytes(byte[] x, byte[] y, string what, ref string why)
    {
        if (x.Length != y.Length) { why = $"{what}: length {x.Length} vs {y.Length}"; return false; }
        for (int i = 0; i < x.Length; i++)
            if (x[i] != y[i]) { why = $"{what}: byte {i} is {x[i]:X2} (managed) vs {y[i]:X2} (emitted)"; return false; }
        return true;
    }

    static bool Words(uint[] x, uint[] y, string what, ref string why)
    {
        for (int i = 0; i < x.Length; i++)
            if (x[i] != y[i]) { why = $"{what}: 0x{0x3000 + i * 4:X4} is {x[i]:X8} (managed) vs {y[i]:X8} (emitted)"; return false; }
        return true;
    }

    static bool Scalar<T>(T x, T y, string what, ref string why) where T : IEquatable<T>
    {
        if (x.Equals(y)) return true;
        why = $"{what}: {x} (managed) vs {y} (emitted)";
        return false;
    }

    static bool Block(byte* x, byte* y, int size, (int, int)[] skip, string what, Type layout, ref string why)
    {
        for (int i = 0; i < size; i++)
        {
            if (skip != null && skip.Any(r => i >= r.Item1 && i < r.Item2))
                continue;
            if (x[i] != y[i])
            {
                why = $"{what}: byte 0x{i:X} ({FieldAt(layout, i)}) is {x[i]:X2} (managed) vs {y[i]:X2} (emitted)";
                return false;
            }
        }
        return true;
    }

    static string FieldAt(Type t, int offset)
    {
        if (t == null) return "?";
        string best = "?";
        int bestOff = -1;
        foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            int o = (int)Marshal.OffsetOf(t, f.Name);
            if (o <= offset && o > bestOff) { bestOff = o; best = f.Name + (offset != o ? $"+{offset - o}" : ""); }
        }
        return best;
    }

    // Every value-typed instance field of the two objects (bools, counters, the GS's
    // transfer state): what the dumps above do not already cover.
    static bool Fields(object x, object y, ref string why)
    {
        for (Type t = x.GetType(); t != null && t != typeof(object); t = t.BaseType)
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                Type ft = f.FieldType;
                if (ft.IsPointer || !(ft.IsPrimitive || ft.IsEnum) || ft == typeof(IntPtr) || ft == typeof(UIntPtr))
                    continue;
                object vx = f.GetValue(x), vy = f.GetValue(y);
                if (!Equals(vx, vy)) { why = $"{t.Name}.{f.Name}: {vx} (managed) vs {vy} (emitted)"; return false; }
            }
        return true;
    }

    // ---------------------------------------------------------------- streams

    // A+D addresses: the state registers the kernels own, the vertex registers that do
    // not kick, the transfer parameters, and NOP. LABEL is the barrier a run can hold.
    static readonly uint[] AdRegs =
    {
        0x00, 0x01, 0x02, 0x03, 0x0A, 0x0C, 0x0D, 0x08, 0x09, 0x14, 0x15, 0x18, 0x19, 0x1A, 0x1B,
        0x22, 0x34, 0x35, 0x36, 0x37, 0x3B, 0x3D, 0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47,
        0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F, 0x50, 0x51, 0x52, 0x7F,
    };
    static readonly byte[] BatchableDescs = { 0x0, 0x1, 0x2, 0x3, 0xA, 0xC, 0xD, 0xF };
    static readonly byte[] OtherDescs = { 0x8, 0x9, 0xE, 0xB };   // per-qword PACKED lists
    static readonly byte[] ReglistDescs = { 0x0, 0x1, 0x2, 0x3, 0x8, 0x9, 0xA, 0xC, 0xD, 0xE, 0xF };

    static ulong[] Stream(Random rng)
    {
        var q = new List<ulong>();
        int tags = 1 + rng.Next(rng.Next(4) == 0 ? 12 : 4);
        for (int t = 0; t < tags; t++)
        {
            bool eop = t == tags - 1 || rng.Next(10) == 0;
            int roll = rng.Next(100);
            uint flg = roll < 60 ? 0u : roll < 85 ? 1u : roll < 95 ? 2u : 3u;
            uint nloop = rng.Next(12) == 0 ? 0u : (uint)(1 + rng.Next(rng.Next(3) == 0 ? 40 : 6));
            int kind = rng.Next(10);
            int nreg = kind < 3 ? 1 : 1 + rng.Next(16);
            byte[] desc = new byte[16];
            for (int i = 0; i < 16; i++)
                desc[i] = flg == 1 ? ReglistDescs[rng.Next(ReglistDescs.Length)]
                    : kind < 5 ? (byte)0xE
                    : kind < 9 ? BatchableDescs[rng.Next(BatchableDescs.Length)]
                    : rng.Next(3) == 0 ? OtherDescs[rng.Next(OtherDescs.Length)] : BatchableDescs[rng.Next(BatchableDescs.Length)];
            ulong regList = 0;
            for (int i = 0; i < 16; i++)
                regList |= (ulong)desc[i] << (i * 4);
            bool pre = rng.Next(2) == 0;
            ulong prim = (ulong)rng.Next(0x800) & ~0x7UL | (ulong)rng.Next(8);
            q.Add(Tag(nloop, eop, pre, prim, flg, nreg));
            q.Add(regList);

            int payload = flg == 0 ? (int)nloop * nreg : flg == 1 ? ((int)nloop * nreg + 1) / 2 : (int)nloop;
            for (int p = 0; p < payload; p++)
            {
                if (flg == 0 && desc[p % nreg] == 0xE)
                {
                    uint reg = rng.Next(60) == 0 ? 0x62u : AdRegs[rng.Next(AdRegs.Length)];
                    q.Add(Value(rng, reg));
                    q.Add(reg | ((ulong)rng.Next(2) << 7));
                }
                else
                {
                    q.Add(Random64(rng));
                    q.Add(Random64(rng));
                }
            }
            if (eop && rng.Next(3) != 0)
                break;
        }
        return q.ToArray();
    }

    // Vertices that draw: one PACKED vertex layout (RGBAQ/ST/UV + XYZ2/XYZF2) under PRE,
    // PRIM written with the type it already has, so the applied state stays applied.
    static ulong[] DrawStream(Random rng)
    {
        var q = new List<ulong>();
        int tags = 1 + rng.Next(3);
        for (int t = 0; t < tags; t++)
        {
            bool eop = t == tags - 1;
            byte[][] layouts = {
                new byte[] { 0x1, 0x5 }, new byte[] { 0x1, 0x2, 0x5 }, new byte[] { 0x3, 0x1, 0x4 }, new byte[] { 0x2, 0x1, 0x5 },
                new byte[] { 0x2, 0x1, 0x4 }, new byte[] { 0x1, 0x4 }, new byte[] { 0x3, 0x5 }, new byte[] { 0x2, 0x4 },
                new byte[] { 0x1, 0x3, 0x5 }, new byte[] { 0x3, 0x1, 0x5 }, new byte[] { 0x1, 0x3, 0x4 }, new byte[] { 0x2, 0x5 },
                new byte[] { 0x3, 0x4 }, new byte[] { 0x1, 0x2, 0x4 },
                new byte[] { 0x2, 0xF, 0x1, 0x5 }, new byte[] { 0xA, 0x2, 0x1, 0x4 }, new byte[] { 0xF, 0x5 },
                new byte[] { 0x1, 0x1, 0x5 }, new byte[] { 0x3, 0xF, 0xA, 0x4 }, new byte[] { 0x2, 0x2, 0x1, 0x5 } };
            byte[] desc = layouts[rng.Next(layouts.Length)];
            uint nloop = (uint)(1 + rng.Next(rng.Next(2) == 0 ? 6 : 30));
            ulong regList = 0;
            for (int i = 0; i < desc.Length; i++)
                regList |= (ulong)desc[i] << (i * 4);
            q.Add(Tag(nloop, eop, false, 0, 0, desc.Length));
            q.Add(regList);
            for (int v = 0; v < nloop; v++)
                for (int r = 0; r < desc.Length; r++)
                {
                    if (desc[r] == 0x5 || desc[r] == 0x4)
                    {
                        // X, Y in 12.4 near the offset; Z, F.
                        ulong x = (ulong)(0x8000 + rng.Next(0x2000)), y = (ulong)(0x8000 + rng.Next(0x2000));
                        q.Add(x | (y << 32));
                        q.Add((ulong)(uint)rng.Next() | ((ulong)rng.Next(256) << 36) | ((ulong)rng.Next(2) << 47));
                    }
                    else
                    {
                        q.Add(Random64(rng));
                        q.Add(Random64(rng));
                    }
                }
        }
        return q.ToArray();
    }

    static ulong Tag(uint nloop, bool eop, bool pre, ulong prim, uint flg, int nreg) =>
        nloop | (eop ? 1UL << 15 : 0) | (pre ? 1UL << 46 : 0) | ((prim & 0x7FF) << 47) |
        ((ulong)flg << 58) | ((ulong)(nreg & 0xF) << 60);

    static ulong Random64(Random rng) => ((ulong)(uint)rng.Next() << 32) | (uint)rng.Next() | ((ulong)rng.Next(2) << 63);

    // Register values that stay inside what the fixture can take: FRAME/ZBUF pages, sane
    // scissors and offsets, and a PRMODE/PRMODECONT/PRIM that may switch the context.
    static ulong Value(Random rng, uint reg)
    {
        switch (reg)
        {
            case 0x4C: case 0x4D:   // FRAME: FBP, FBW, PSM, FBMSK
                return (ulong)rng.Next(0x1FF) | ((ulong)rng.Next(11) << 16) | ((ulong)(rng.Next(2) == 0 ? 0 : 2) << 24) | ((ulong)(uint)rng.Next() << 32);
            case 0x40: case 0x41:   // SCISSOR
                {
                    ulong x0 = (ulong)rng.Next(200), x1 = (ulong)rng.Next(700), y0 = (ulong)rng.Next(200), y1 = (ulong)rng.Next(500);
                    return x0 | (x1 << 16) | (y0 << 32) | (y1 << 48);
                }
            default:
                return Random64(rng);
        }
    }

    static void DumpStream(ulong[] stream, int pos, int size)
    {
        for (int i = 0; i < stream.Length / 2; i++)
            Console.WriteLine($"{(i >= pos && i < pos + size ? ">" : " ")} {i,4}: {stream[i * 2 + 1]:X16} {stream[i * 2]:X16}");
    }

    // ---------------------------------------------------------------- reflection

    static object GetField(object o, string name)
    {
        for (Type t = o.GetType(); t != null; t = t.BaseType)
        {
            FieldInfo f = t.GetField(name, All);
            if (f != null) return f.GetValue(o);
        }
        throw new MissingFieldException(o.GetType().Name, name);
    }

    static void SetField(object o, string name, object value)
    {
        for (Type t = o.GetType(); t != null; t = t.BaseType)
        {
            FieldInfo f = t.GetField(name, All);
            if (f != null) { f.SetValue(o, value); return; }
        }
        throw new MissingFieldException(o.GetType().Name, name);
    }

    static void SetProperty(object o, string name, object value) =>
        o.GetType().GetProperty(name, All)!.SetValue(o, value);
}
