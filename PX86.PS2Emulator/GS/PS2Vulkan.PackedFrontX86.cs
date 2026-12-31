using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using X64Reg = global::PX86.PS2Emulator.EE.JITx86.X64Reg;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.GS
{
    // ============================================================================
    //  The emitted front-end kernels: RunPackedManaged's contract in x64, one per
    //  payload form (PACKED, A+D), built once.
    //
    //    int kernel(GsPackedRun* run)
    //
    //  Leaf, no calls; either x64 calling convention (only the argument register
    //  differs, and every register it uses is saved or volatile in both). Registers
    //  for the whole loop:
    //    RBX run    RSI current qword    RDI end of payload    R12 register list
    //    R13 register index    R14 register count    R15 GS registers    RBP FIFO
    //  (R13/R14 PACKED only.)
    //  A vertex is assembled in XMM3..5 (X Y FixedX FixedY | Z Color Fog S | T Q U V)
    //  and stored from there into run->V, the FIFO and the pending batch. Offsets come
    //  from the real structs at build time.
    // ============================================================================
    internal unsafe partial class PS2Vulkan
    {
        private static bool packedKernelTried;
        // Off for tools comparing the reference kernel with the emitted one.
        internal static bool PackedKernelEnabled = true;
        // The steady-state strip iteration in the PACKED kernel. Off only for tools.
        internal static bool SteadyStripEnabled = true;
        private static readonly int FrontBatchRent = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchRent));
        private static readonly int FrontBatchReturn = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchReturn));
        private static readonly int FrontBatchIndex = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchIndex));
        private static readonly int FrontBatchFreeTop = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchFreeTop));
        private static readonly int FrontBatchFreeRing = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchFreeRing));
        private static readonly int FrontBatchItems = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.BatchItems));
        private static readonly int FrontPendItems = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.PendItems));
        private static readonly int FrontPendCount = (int)Marshal.OffsetOf<GsFrontState>(nameof(GsFrontState.PendCount));
        // PSHUFB mask gathering PACKED RGBAQ's four low bytes (R G B A) into one dword.
        private static readonly byte* RgbaqGather = MakeRgbaqGather();
        private static byte* MakeRgbaqGather()
        {
            byte* m = (byte*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(16, 16);
            for (int i = 0; i < 16; i++) m[i] = 0x80;
            m[0] = 0; m[1] = 4; m[2] = 8; m[3] = 12;
            return m;
        }
        // The steady iteration's register bodies, one per list before the vertex (1 to 3
        // registers, each NOP RGBAQ ST UV FOG: 5 + 25 + 125), by index; filled with the
        // PACKED kernel's addresses once it is placed.
        private const int SteadyBodyCount = 5 + 25 + 125;
        // PAND mask keeping PACKED XYZ's X and Y (bits 0-15 and 32-47 of the low half).
        private static readonly uint* XyMask = MakeXyMask();
        private static uint* MakeXyMask()
        {
            uint* m = (uint*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(16, 16);
            m[0] = 0xFFFF; m[1] = 0xFFFF; m[2] = 0; m[3] = 0;
            return m;
        }
        // The lean strip loop per register list (same index as the bodies).
        private static readonly long* LeanStripTable =
            (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(SteadyBodyCount * 8));
        private static readonly long* SteadyBodyTable =
            (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(SteadyBodyCount * 8));
        // The register dispatch tables (PACKED, A+D): each register's handler address.
        private static readonly long*[] DispatchTables =
        {
            (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(128 * 8),
            (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(128 * 8),
        };
        // The A+D kernel (PackedKernel is the PACKED one).
        internal static delegate* unmanaged[SuppressGCTransition]<GsPackedRun*, int> AdKernel;

        internal static void EnsurePackedKernel()
        {
            if (packedKernelTried)
                return;
            packedKernelTried = true;
            if (!PackedKernelEnabled || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;
            if (!Pk.LayoutAsExpected)
                return;
            PackedKernel = BuildFrontKernel(0);
            AdKernel = BuildFrontKernel(1);
        }

        private static int Off<T>(string field) where T : unmanaged => (int)Marshal.OffsetOf<T>(field);

        internal static class Pk
        {
            // GsPackedRun.
            internal static readonly int Words, Regs, Vr, Ps, Items, Q, End, RegIndex, RegCount, Ofx, Ofy, PrimType, UseUV,
                PendCount, PendCapacity, Prepared, PrepareFailedQ, Drew, V, FrameReady, ImagePending,
                Flags, Epoch, Ctx, CtxCur, LastBase, ClutElide;

            // GSVertex, 48 bytes.
            internal static readonly int VQ = Off<GSVertex>(nameof(GSVertex.Q));

            // GSState.VertexRegisters.
            internal static readonly int RGBAQ = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.RGBAQ));
            internal static readonly int ST = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.ST));
            internal static readonly int UV = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.UV));
            internal static readonly int FOG = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.FOG));
            internal static readonly int PackedQBits = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.PackedQBits));
            internal static readonly int PRIM = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.PRIM));
            internal static readonly int PRMODECONT = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.PRMODECONT));
            internal static readonly int PRMODE = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.PRMODE));
            internal static readonly int SMODE2 = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.SMODE2));
            internal static readonly int BITBLTBUF = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.BITBLTBUF));
            internal static readonly int TRXPOS = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TRXPOS));
            internal static readonly int TRXREG = Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TRXREG));

            // Structs holding bools: their managed layout, measured.
            internal static readonly int PsHead, PsTail, PsNext, PsType, PsCount, PsStripParity, PsFanCount, PsRestart;
            internal static readonly int PrimKind, PrimA, PrimB, PrimC, PrimOdd, PrimFirst, PrimSize;
            internal static readonly int FlagTarget, FlagTextured, FlagUntextured, FlagApplied, FlagLastUntextured, FlagEpoch;
            internal static readonly int CtxSize, CtxOfx, CtxOfy;
            internal static readonly Dictionary<string, int> CtxField = new();
            internal static readonly bool LayoutAsExpected;

            static Pk()
            {
                // GsPackedRun is blittable: its marshaled layout is its layout.
                Words = Off<GsPackedRun>(nameof(GsPackedRun.Words));
                Regs = Off<GsPackedRun>(nameof(GsPackedRun.Regs));
                Vr = Off<GsPackedRun>(nameof(GsPackedRun.Vr));
                Ps = Off<GsPackedRun>(nameof(GsPackedRun.Ps));
                Items = Off<GsPackedRun>(nameof(GsPackedRun.Items));
                Q = Off<GsPackedRun>(nameof(GsPackedRun.Q));
                End = Off<GsPackedRun>(nameof(GsPackedRun.End));
                RegIndex = Off<GsPackedRun>(nameof(GsPackedRun.RegIndex));
                RegCount = Off<GsPackedRun>(nameof(GsPackedRun.RegCount));
                Ofx = Off<GsPackedRun>(nameof(GsPackedRun.Ofx));
                Ofy = Off<GsPackedRun>(nameof(GsPackedRun.Ofy));
                PrimType = Off<GsPackedRun>(nameof(GsPackedRun.PrimType));
                UseUV = Off<GsPackedRun>(nameof(GsPackedRun.UseUV));
                PendCount = Off<GsPackedRun>(nameof(GsPackedRun.PendCount));
                PendCapacity = Off<GsPackedRun>(nameof(GsPackedRun.PendCapacity));
                Prepared = Off<GsPackedRun>(nameof(GsPackedRun.Prepared));
                PrepareFailedQ = Off<GsPackedRun>(nameof(GsPackedRun.PrepareFailedQ));
                Drew = Off<GsPackedRun>(nameof(GsPackedRun.Drew));
                V = Off<GsPackedRun>(nameof(GsPackedRun.V));
                FrameReady = Off<GsPackedRun>(nameof(GsPackedRun.FrameReady));
                ImagePending = Off<GsPackedRun>(nameof(GsPackedRun.ImagePending));
                Flags = Off<GsPackedRun>(nameof(GsPackedRun.Flags));
                Epoch = Off<GsPackedRun>(nameof(GsPackedRun.Epoch));
                Ctx = Off<GsPackedRun>(nameof(GsPackedRun.Ctx));
                CtxCur = Off<GsPackedRun>(nameof(GsPackedRun.CtxCur));
                LastBase = Off<GsPackedRun>(nameof(GsPackedRun.LastBase));
                ClutElide = Off<GsPackedRun>(nameof(GsPackedRun.ClutElide));

                PrimitiveStream ps = default;
                ref byte p0 = ref Unsafe.As<PrimitiveStream, byte>(ref ps);
                PsHead = Rel(ref p0, ref ps.head); PsTail = Rel(ref p0, ref ps.tail); PsNext = Rel(ref p0, ref ps.next); PsType = Rel(ref p0, ref ps.type);
                PsCount = Rel(ref p0, ref ps.count); PsStripParity = Rel(ref p0, ref ps.stripParity);
                PsFanCount = Rel(ref p0, ref ps.fanPrimitiveCount); PsRestart = Rel(ref p0, ref ps.restartHostIndexedCarry);

                VkPendingPrim prim = default;
                ref byte q0 = ref Unsafe.As<VkPendingPrim, byte>(ref prim);
                PrimKind = Rel(ref q0, ref prim.Kind); PrimA = Rel(ref q0, ref prim.A); PrimB = Rel(ref q0, ref prim.B);
                PrimC = Rel(ref q0, ref prim.C); PrimOdd = Rel(ref q0, ref prim.Odd); PrimFirst = Rel(ref q0, ref prim.First);
                PrimSize = Unsafe.SizeOf<VkPendingPrim>();

                DrawCacheFlags flags = default;
                ref byte f0 = ref Unsafe.As<DrawCacheFlags, byte>(ref flags);
                FlagTarget = Rel(ref f0, ref flags.DrawTargetDirty); FlagTextured = Rel(ref f0, ref flags.TexturedConfigDirty);
                FlagUntextured = Rel(ref f0, ref flags.UntexturedConfigDirty); FlagApplied = Rel(ref f0, ref flags.HasAppliedConfig);
                FlagLastUntextured = Rel(ref f0, ref flags.LastConfigWasUntextured); FlagEpoch = Rel(ref f0, ref flags.SeenRenderTargetEpoch);

                GSState.FrameContext c = default;
                ref byte c0 = ref Unsafe.As<GSState.FrameContext, byte>(ref c);
                CtxSize = Unsafe.SizeOf<GSState.FrameContext>();
                CtxOfx = Rel(ref c0, ref c.OFX); CtxOfy = Rel(ref c0, ref c.OFY);
                CtxField["TEST"] = Rel(ref c0, ref c.TEST); CtxField["ALPHA"] = Rel(ref c0, ref c.ALPHA);
                CtxField["CLAMP"] = Rel(ref c0, ref c.CLAMP); CtxField["TEX1"] = Rel(ref c0, ref c.TEX1);
                CtxField["FBA"] = Rel(ref c0, ref c.FBA); CtxField["MIPTBP1"] = Rel(ref c0, ref c.MIPTBP1);
                CtxField["MIPTBP2"] = Rel(ref c0, ref c.MIPTBP2); CtxField["ZBUF"] = Rel(ref c0, ref c.ZBUF);
                CtxField["SCISSOR"] = Rel(ref c0, ref c.SCISSOR); CtxField["FRAME"] = Rel(ref c0, ref c.FRAME);
                CtxField["XYOFFSET"] = Rel(ref c0, ref c.XYOFFSET);
                CtxField["FBP"] = Rel(ref c0, ref c.FBP); CtxField["FBW"] = Rel(ref c0, ref c.FBW);
                CtxField["PSM"] = Rel(ref c0, ref c.PSM); CtxField["FBMSK"] = Rel(ref c0, ref c.FBMSK);
                CtxField["ZBP"] = Rel(ref c0, ref c.ZBP); CtxField["ZPSM"] = Rel(ref c0, ref c.ZPSM);
                CtxField["ZMSK"] = Rel(ref c0, ref c.ZMSK);
                CtxField["SCAX0"] = Rel(ref c0, ref c.SCAX0); CtxField["SCAX1"] = Rel(ref c0, ref c.SCAX1);
                CtxField["SCAY0"] = Rel(ref c0, ref c.SCAY0); CtxField["SCAY1"] = Rel(ref c0, ref c.SCAY1);
                CtxField["TEX0"] = Rel(ref c0, ref c.TEX0);
                CtxField["TBP0"] = Rel(ref c0, ref c.Texture.TBP0); CtxField["TBW"] = Rel(ref c0, ref c.Texture.TBW);
                CtxField["TPSM"] = Rel(ref c0, ref c.Texture.PSM); CtxField["TW"] = Rel(ref c0, ref c.Texture.TW);
                CtxField["TH"] = Rel(ref c0, ref c.Texture.TH); CtxField["TCC"] = Rel(ref c0, ref c.Texture.TCC);
                CtxField["TFX"] = Rel(ref c0, ref c.Texture.TFX); CtxField["CBP"] = Rel(ref c0, ref c.Texture.CBP);
                CtxField["CPSM"] = Rel(ref c0, ref c.Texture.CPSM); CtxField["CSM"] = Rel(ref c0, ref c.Texture.CSM);
                CtxField["CSA"] = Rel(ref c0, ref c.Texture.CSA); CtxField["CLD"] = Rel(ref c0, ref c.Texture.CLD);

                // The vertex is moved as three 16-byte lanes: X Y FixedX FixedY | Z Color Fog S | T Q U V.
                LayoutAsExpected = sizeof(GSVertex) == 48 &&
                    Off<GSVertex>(nameof(GSVertex.X)) == 0 && Off<GSVertex>(nameof(GSVertex.Y)) == 4 &&
                    Off<GSVertex>(nameof(GSVertex.FixedX)) == 8 && Off<GSVertex>(nameof(GSVertex.FixedY)) == 12 &&
                    Off<GSVertex>(nameof(GSVertex.Z)) == 16 && Off<GSVertex>(nameof(GSVertex.Color)) == 20 &&
                    Off<GSVertex>(nameof(GSVertex.Fog)) == 24 && Off<GSVertex>(nameof(GSVertex.S)) == 28 &&
                    Off<GSVertex>(nameof(GSVertex.T)) == 32 && VQ == 36 &&
                    Off<GSVertex>(nameof(GSVertex.U)) == 40 && Off<GSVertex>(nameof(GSVertex.V)) == 44;
            }

            private static int Rel<T>(ref byte origin, ref T field) =>
                (int)Unsafe.ByteOffset(ref origin, ref Unsafe.As<T, byte>(ref field));
        }

        // The state registers a held-value rewrite leaves untouched (HeldRegister): where
        // each lives (context 0/1 field, or a GS register) and whether it compares masked.
        private static readonly (uint Reg, int Ctx, string Field, int RegOffset, bool FogMask)[] HeldRegisters =
        {
            (GIF_TEST_1, 0, "TEST", 0, false), (GIF_TEST_2, 1, "TEST", 0, false),
            (GIF_ALPHA_1, 0, "ALPHA", 0, false), (GIF_ALPHA_2, 1, "ALPHA", 0, false),
            (GIF_CLAMP_1, 0, "CLAMP", 0, false), (GIF_CLAMP_2, 1, "CLAMP", 0, false),
            (GIF_TEX1_1, 0, "TEX1", 0, false), (GIF_TEX1_2, 1, "TEX1", 0, false),
            (GIF_FBA_1, 0, "FBA", 0, false), (GIF_FBA_2, 1, "FBA", 0, false),
            (GIF_MIPTBP1_1, 0, "MIPTBP1", 0, false), (GIF_MIPTBP1_2, 1, "MIPTBP1", 0, false),
            (GIF_MIPTBP2_1, 0, "MIPTBP2", 0, false), (GIF_MIPTBP2_2, 1, "MIPTBP2", 0, false),
            (GIF_ZBUF_1, 0, "ZBUF", 0, false), (GIF_ZBUF_2, 1, "ZBUF", 0, false),
            (GIF_SCISSOR_1, 0, "SCISSOR", 0, false), (GIF_SCISSOR_2, 1, "SCISSOR", 0, false),
            (GIF_FRAME_1, 0, "FRAME", 0, false), (GIF_FRAME_2, 1, "FRAME", 0, false),
            (GIF_TEXA, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TEXA)), false),
            (GIF_SCANMSK, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.SCANMSK)), false),
            (GIF_DIMX, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.DIMX)), false),
            (GIF_DTHE, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.DTHE)), false),
            (GIF_COLCLAMP, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.COLCLAMP)), false),
            (GIF_PABE, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.PABE)), false),
            (GIF_FOGCOL, -1, null, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.FOGCOL)), true),
        };

        private static delegate* unmanaged[SuppressGCTransition]<GsPackedRun*, int> BuildFrontKernel(int mode)
        {
            var steadyBodies = new int[SteadyBodyCount];
            var leanBodies = new int[SteadyBodyCount];
            bool ad = mode == 1;
            X64Emitter x = new X64Emitter();
            var toAdvance = new List<int>();
            var toLoop = new List<int>();
            var exitRegister = new List<int>();
            var exitPrepare = new List<int>();
            var exitFull = new List<int>();
            var exitMark = new List<int>();
            var toFifo = new List<int>();
            int V = Pk.V;

            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            // The one argument: RCX (Windows x64), RDI (System V).
            x.MovReg64Reg64(RBX, OperatingSystem.IsWindows() ? RCX : RDI);
            x.Mov64(RSI, RBX, Pk.Words);
            x.MovReg64Reg64(RDI, RSI);
            x.Movsxd64FromMem32(RAX, RBX, Pk.Q);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RSI, RAX);
            x.Movsxd64FromMem32(RAX, RBX, Pk.End);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RDI, RAX);
            x.Mov64(R12, RBX, Pk.Regs);
            x.Mov32(R13, RBX, Pk.RegIndex);
            x.Mov32(R14, RBX, Pk.RegCount);
            x.Mov64(R15, RBX, Pk.Vr);
            x.Mov64(RBP, RBX, Pk.Ps);
            if (!ad)
            {
                // The register list's pattern for the steady-state strip iteration, worked out
                // the first time an iteration could use it (-1 until then).
                x.SubRspImm32(8);
                x.MovMem32Imm32(X64Reg.RSP, 0, -1);
            }

            // ---- dispatch: EAX = register, R8 = lo, R9 = hi ----
            int loop = x.Position;
            if (!ad && SteadyStripEnabled)
                EmitSteadyStrip(loop);
            // (pattern: 1 = RGBAQ XYZ2, 2 = ST RGBAQ XYZ2, 3 = RGBAQ ST XYZ2, + 4 when the
            //  vertex register is XYZF2, 0 = none)
            // The register list as a steady pattern, to the stack slot: 2 to 4 registers, the
            // last XYZ2 or XYZF2, the others each NOP, RGBAQ, ST, UV or FOG. The word: bit 0
            // set, bit 1 XYZF2, bits 2-3 the count before the vertex, then a 3-bit code per
            // register in list order from bit 4 (0 NOP, 1 RGBAQ, 2 ST, 3 UV, 4 FOG); 0 none.
            void EmitPattern()
            {
                x.Xor32RegReg(RAX, RAX);
                var done = new List<int>();
                var notThis = new List<int>();
                for (int n = 2; n <= 4; n++)
                {
                    foreach (int k in notThis) x.PatchRel32(k, x.Position);
                    notThis.Clear();
                    x.Cmp32Imm(R14, n); notThis.Add(x.JnzRel32Placeholder());
                    x.Mov32(RCX, R12, 0);
                    // The vertex: XYZF2 (flag) or XYZ2.
                    x.MovReg32Reg32(RDX, RCX);
                    if (n > 1) x.Shr32Imm(RDX, (byte)(8 * (n - 1)));
                    x.And32Imm(RDX, 0xFF);
                    x.MovReg32Imm32(RAX, 1 | ((n - 1) << 2));
                    x.Cmp32Imm(RDX, (int)GIF_XYZF2);
                    int plain = x.JnzRel32Placeholder();
                    x.Or32Imm(RAX, 2);
                    int vertexOk = x.JmpRel32Placeholder();
                    x.PatchRel32(plain, x.Position);
                    x.Cmp32Imm(RDX, (int)GIF_XYZ2);
                    int isPlain = x.JeRel32Placeholder();
                    x.Xor32RegReg(RAX, RAX);
                    done.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(isPlain, x.Position);
                    x.PatchRel32(vertexOk, x.Position);
                    int bodyBase = n == 2 ? 0 : n == 3 ? 5 : 30;
                    x.Or32Imm(RAX, bodyBase << 16);
                    for (int k = 0; k < n - 1; k++)
                    {
                        x.MovReg32Reg32(RDX, RCX);
                        if (k > 0) x.Shr32Imm(RDX, (byte)(8 * k));
                        x.And32Imm(RDX, 0xFF);
                        var mapped = new List<int>();
                        int weight = k == 0 ? 1 : k == 1 ? 5 : 25;
                        foreach ((uint reg, int code) in new[] { (GIF_PACKED_NOP, 0), (GIF_RGBAQ, 1), (GIF_ST, 2), (GIF_UV, 3), (GIF_FOG, 4) })
                        {
                            x.Cmp32Imm(RDX, (int)reg);
                            int next = x.JnzRel32Placeholder();
                            if (code != 0) x.Add32Imm(RAX, (code << (4 + 3 * k)) + ((code * weight) << 16));
                            mapped.Add(x.JmpRel32Placeholder());
                            x.PatchRel32(next, x.Position);
                        }
                        x.Xor32RegReg(RAX, RAX);
                        done.Add(x.JmpRel32Placeholder());
                        foreach (int m in mapped) x.PatchRel32(m, x.Position);
                    }
                    done.Add(x.JmpRel32Placeholder());
                }
                foreach (int k in notThis) x.PatchRel32(k, x.Position);
                x.Xor32RegReg(RAX, RAX);
                foreach (int k in done) x.PatchRel32(k, x.Position);
                x.MovMem32(X64Reg.RSP, 0, RAX);
            }
            x.Cmp64RegReg(RSI, RDI);
            int toDone = x.JaeRel32Placeholder();
            x.Mov64(R8, RSI, 0);
            x.Mov64(R9, RSI, 8);
            if (ad)
            {
                x.MovReg64Reg64(RAX, R9);
                x.And32Imm(RAX, 0x7F);
            }
            else
            {
                x.Movzx32FromMem8BaseIndex(RAX, R12, R13);
            }
            // ---- dispatch: one table jump on the register (DispatchTable[mode]) ----
            // The register's handler straight from a 128-entry table, filled once the kernel
            // is placed. The compare chain below is never run: it stays only as the record of
            // which handler each register goes to (its placeholders are patched as before),
            // and its fall-through is the table's default.
            x.MovReg64Imm64(RCX, (long)DispatchTables[mode]);
            x.Mov64BaseIndexScale8(RCX, RCX, RAX);
            x.JmpReg(RCX);
            var dispatchCases = new List<(int Reg, int Patch)>();
            int Case(int reg)
            {
                x.Cmp32Imm(RAX, reg);
                int patch = x.JeRel32Placeholder();
                dispatchCases.Add((reg, patch));
                return patch;
            }
            var toVertex = new int[4];
            toVertex[0] = Case((int)GIF_XYZ2);
            toVertex[1] = Case((int)GIF_XYZF2);
            int toRgbaq = Case((int)GIF_RGBAQ);
            int toSt = Case((int)GIF_ST);
            int toUv = Case((int)GIF_UV);
            toVertex[2] = Case((int)GIF_XYZ3);
            toVertex[3] = Case((int)GIF_XYZF3);
            int toFog = Case((int)GIF_FOG);
            int toPrim = Case((int)GIF_PRIM);
            toAdvance.Add(Case((int)GIF_PACKED_NOP));
            if (ad)
            {
                toAdvance.Add(Case((int)GIF_AD_NOP));
            }
            var heldEntries = new int[HeldRegisters.Length];
            for (int i = 0; i < HeldRegisters.Length; i++)
            {
                heldEntries[i] = Case((int)HeldRegisters[i].Reg);
            }
            int toTex01 = Case((int)GIF_TEX0_1);
            int toTex02 = Case((int)GIF_TEX0_2);
            int toXyoffset1 = Case((int)GIF_XYOFFSET_1);
            int toXyoffset2 = Case((int)GIF_XYOFFSET_2);
            int toPrmodecont = -1, toPrmode = -1;
            var toTransfer = new (int Jump, int Offset)[3];
            if (ad)
            {
                toPrmodecont = Case((int)GIF_PRMODECONT);
                toPrmode = Case((int)GIF_PRMODE);
                toTransfer[0] = (Case((int)GIF_BITBLTBUF), Pk.BITBLTBUF);
                toTransfer[1] = (Case((int)GIF_TRXPOS), Pk.TRXPOS);
                toTransfer[2] = (Case((int)GIF_TRXREG), Pk.TRXREG);
            }
            int dispatchDefault = x.Position;
            exitRegister.Add(x.JmpRel32Placeholder());

            // ---- advance to the next qword ----
            int advance = x.Position;
            x.Add64Imm(RSI, 16);
            if (!ad)
            {
                x.Add32Imm(R13, 1);
                x.Cmp32RegReg(R13, R14);
                toLoop.Add(x.JnzRel32Placeholder());
                x.Xor32RegReg(R13, R13);
            }
            toLoop.Add(x.JmpRel32Placeholder());

            // ---- RGBAQ ----
            x.PatchRel32(toRgbaq, x.Position);
            if (!ad)
            {
                // PACKED: R, G, B, A are the low bytes of the four fields; Q from the last ST.
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0xFF);
                x.MovReg64Reg64(RCX, R8); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 8); x.Or32RegReg(RAX, RCX);
                x.MovReg64Reg64(RCX, R9); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 16); x.Or32RegReg(RAX, RCX);
                x.MovReg64Reg64(RCX, R9); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 24); x.Or32RegReg(RAX, RCX);
                x.Mov32(RCX, R15, Pk.PackedQBits);
                x.Shl64Imm(RCX, 32);
                x.Or64RegReg(RAX, RCX);
                x.MovMem64(R15, Pk.RGBAQ, RAX);
            }
            else
            {
                // A+D: the raw register, Q 0 -> 1.0, NaN -> FLT_MAX.
                x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 32);
                x.Cmp32Imm(RAX, 0);
                int qNonZero = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RCX, 0x3F800000);
                int combine1 = x.JmpRel32Placeholder();
                x.PatchRel32(qNonZero, x.Position);
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0x7FFFFFFF);
                x.Cmp32Imm(RCX, 0x7F800000);
                int keep = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RCX, 0x7F7FFFFF);
                x.PatchRel32(combine1, x.Position);
                x.MovReg32Reg32(RAX, R8);
                x.Shl64Imm(RCX, 32);
                x.Or64RegReg(RAX, RCX);
                x.MovMem64(R15, Pk.RGBAQ, RAX);
                toAdvance.Add(x.JmpRel32Placeholder());
                x.PatchRel32(keep, x.Position);
                x.MovMem64(R15, Pk.RGBAQ, R8);
            }
            toAdvance.Add(x.JmpRel32Placeholder());

            // ---- ST ----
            x.PatchRel32(toSt, x.Position);
            x.MovMem64(R15, Pk.ST, R8);
            if (!ad)
            {
                // PACKED Q: 0 -> FLT_MIN, NaN -> FLT_MAX.
                x.MovReg32Reg32(RAX, R9);
                x.Cmp32Imm(RAX, 0);
                int stNonZero = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 0x00800000);
                int stStore1 = x.JmpRel32Placeholder();
                x.PatchRel32(stNonZero, x.Position);
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0x7FFFFFFF);
                x.Cmp32Imm(RCX, 0x7F800000);
                int stStore2 = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RAX, 0x7F7FFFFF);
                x.PatchRel32(stStore1, x.Position);
                x.PatchRel32(stStore2, x.Position);
                x.MovMem32(R15, Pk.PackedQBits, RAX);
            }
            toAdvance.Add(x.JmpRel32Placeholder());

            // ---- UV ----
            x.PatchRel32(toUv, x.Position);
            if (!ad)
            {
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0x3FFF);
                x.MovReg64Reg64(RCX, R8); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0x3FFF); x.Shl32Imm(RCX, 16); x.Or32RegReg(RAX, RCX);
                x.MovMem64(R15, Pk.UV, RAX);
            }
            else
            {
                x.MovMem64(R15, Pk.UV, R8);
            }
            toAdvance.Add(x.JmpRel32Placeholder());

            // ---- FOG ----
            x.PatchRel32(toFog, x.Position);
            x.MovReg64Reg64(RAX, ad ? R8 : R9);
            x.Shr64Imm(RAX, (byte)(ad ? 56 : 36));
            x.And32Imm(RAX, 0xFF);
            x.MovMem64(R15, Pk.FOG, RAX);
            toAdvance.Add(x.JmpRel32Placeholder());

            // ---- PRIM: ApplyPrimFront ----
            x.PatchRel32(toPrim, x.Position);
            {
                // ECX = PRMODECONT.AC; R11D = EffectivePrim before.
                x.Mov64(RCX, R15, Pk.PRMODECONT); x.And32Imm(RCX, 1);
                x.Mov64(R11, R15, Pk.PRIM);
                x.Cmp32Imm(RCX, 0);
                int ac1 = x.JnzRel32Placeholder();
                x.Mov64(RDX, R15, Pk.PRMODE);
                int acDone1 = x.JmpRel32Placeholder();
                x.PatchRel32(ac1, x.Position);
                x.MovReg64Reg64(RDX, R11);
                x.PatchRel32(acDone1, x.Position);
                x.And32Imm(RDX, 0x7F8); x.And32Imm(R11, 7); x.Or32RegReg(R11, RDX);
                // PRIM = value (AC) or type only.
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0x7FF);
                x.Cmp32Imm(RCX, 0);
                int ac2 = x.JnzRel32Placeholder();
                x.Mov64(RDX, R15, Pk.PRIM);
                x.And64Imm(RDX, -8);
                x.And32Imm(RAX, 7);
                x.Or64RegReg(RDX, RAX);
                x.MovMem64(R15, Pk.PRIM, RDX);
                int stored = x.JmpRel32Placeholder();
                x.PatchRel32(ac2, x.Position);
                x.MovMem64(R15, Pk.PRIM, RAX);
                x.PatchRel32(stored, x.Position);
                // R10D = type, R9D = EffectivePrim after.
                x.Mov64(R10, R15, Pk.PRIM);
                x.Cmp32Imm(RCX, 0);
                int ac3 = x.JnzRel32Placeholder();
                x.Mov64(RDX, R15, Pk.PRMODE);
                int acDone3 = x.JmpRel32Placeholder();
                x.PatchRel32(ac3, x.Position);
                x.MovReg64Reg64(RDX, R10);
                x.PatchRel32(acDone3, x.Position);
                x.And32Imm(RDX, 0x7F8); x.And32Imm(R10, 7);
                x.MovReg32Reg32(R9, R10); x.Or32RegReg(R9, RDX);
                // Attributes or primitive class changed: both config variants are dirty.
                x.Mov64(RDX, RBX, Pk.Flags);
                x.MovReg32Reg32(RAX, R11); x.Xor32RegReg(RAX, R9);
                x.Test32Imm(RAX, 0x7F8);
                int setConfig = x.JnzRel32Placeholder();
                // class(t) = (0x3A94 >> 2t) & 3: 0 point, 1 line, 2 triangle, 3 sprite, 0 type 7.
                x.MovReg32Reg32(RCX, R11); x.And32Imm(RCX, 7); x.Shl32Imm(RCX, 1);
                x.MovReg32Imm32(RAX, 0x3A94); x.Shr32Cl(RAX); x.And32Imm(RAX, 3);
                x.MovReg32Reg32(RCX, R10); x.Shl32Imm(RCX, 1);
                x.MovReg32Imm32(R8, 0x3A94); x.Shr32Cl(R8); x.And32Imm(R8, 3);
                x.Cmp32RegReg(RAX, R8);
                int classSame = x.JeRel32Placeholder();
                x.PatchRel32(setConfig, x.Position);
                x.MovMem8Imm8(RDX, Pk.FlagTextured, 1);
                x.MovMem8Imm8(RDX, Pk.FlagUntextured, 1);
                x.PatchRel32(classSame, x.Position);
                // Context bit changed: the target is dirty.
                x.MovReg32Reg32(RAX, R11); x.Xor32RegReg(RAX, R9);
                x.Test32Imm(RAX, 0x200);
                int contextSame = x.JzRel32Placeholder();
                x.MovMem8Imm8(RDX, Pk.FlagTarget, 1);
                x.PatchRel32(contextSame, x.Position);
                // The FIFO restarts with the new type.
                x.MovMem32(RBP, Pk.PsType, R10);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.MovMem32Imm32(RBP, Pk.PsStripParity, 0);
                x.MovMem32Imm32(RBP, Pk.PsFanCount, 0);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                // The context the next vertices use.
                x.Mov64(RCX, RBX, Pk.Ctx);
                x.MovReg32Reg32(RAX, R9); x.Shr32Imm(RAX, 9); x.And32Imm(RAX, 1);
                x.Imul32RegRegImm32(RAX, RAX, Pk.CtxSize);
                x.Add64RegReg(RCX, RAX);
                x.MovMem64(RBX, Pk.CtxCur, RCX);
                x.Mov32(RAX, RCX, Pk.CtxOfx);
                x.MovMem32(RBX, Pk.Ofx, RAX);
                x.Mov32(RAX, RCX, Pk.CtxOfy);
                x.Mov64(RDX, R15, Pk.SMODE2); x.And32Imm(RDX, 3); x.Cmp32Imm(RDX, 3);
                int fieldPhase = x.JnzRel32Placeholder();
                x.And32Imm(RAX, ~0xF);
                x.PatchRel32(fieldPhase, x.Position);
                x.MovMem32(RBX, Pk.Ofy, RAX);
                x.MovMem32(RBX, Pk.PrimType, R10);
                x.MovReg32Reg32(RAX, R9); x.Shr32Imm(RAX, 8); x.And32Imm(RAX, 1);
                x.MovMem32(RBX, Pk.UseUV, RAX);
                if (!ad)
                    x.MovMem32Imm32(RBX, Pk.Prepared, 0);
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // ---- state registers rewritten with the value they hold ----
            for (int i = 0; i < HeldRegisters.Length; i++)
            {
                var h = HeldRegisters[i];
                x.PatchRel32(heldEntries[i], x.Position);
                if (h.Ctx >= 0)
                {
                    x.Mov64(RCX, RBX, Pk.Ctx);
                    x.Mov64(RCX, RCX, h.Ctx * Pk.CtxSize + Pk.CtxField[h.Field]);
                }
                else
                {
                    x.Mov64(RCX, R15, h.RegOffset);
                }
                if (h.FogMask)
                {
                    x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0xFFFFFF);
                    x.Cmp64RegReg(RCX, RAX);
                }
                else
                {
                    x.Cmp64RegReg(RCX, R8);
                }
                // A rewrite of the value held changes nothing (no dirty bit).
                int changed = x.JnzRel32Placeholder();
                int tail = x.Position;
                if (!ad)
                {
                    if (h.Reg == GIF_CLAMP_1 || h.Reg == GIF_CLAMP_2)
                        x.MovMem32Imm32(RBX, Pk.Prepared, 0);
                }
                toAdvance.Add(x.JmpRel32Placeholder());
                x.PatchRel32(changed, x.Position);
                EmitStoreRegister(x, h.Reg, h.Ctx);
                x.PatchRel32(x.JmpRel32Placeholder(), tail);
            }

            // ---- XYOFFSET: no held-value test (it sets no dirty bit either way) ----
            foreach ((int xyEntry, int ctx) in new[] { (toXyoffset1, 0), (toXyoffset2, 1) })
            {
                x.PatchRel32(xyEntry, x.Position);
                EmitStoreRegister(x, ctx == 0 ? GIF_XYOFFSET_1 : GIF_XYOFFSET_2, ctx);
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // ---- BITBLTBUF / TRXPOS / TRXREG (A+D) ----
            // The held value again: nothing. A new value with rows of a transfer still
            // arriving: managed (it publishes them). Else store it.
            if (ad)
            {
                foreach (var (jump, offset) in toTransfer)
                {
                    x.PatchRel32(jump, x.Position);
                    x.Cmp64(R8, R15, offset);
                    toAdvance.Add(x.JeRel32Placeholder());
                    x.CmpMem32Imm8(RBX, Pk.ImagePending, 0);
                    exitRegister.Add(x.JnzRel32Placeholder());
                    x.MovMem64(R15, offset, R8);
                    toAdvance.Add(x.JmpRel32Placeholder());
                }
            }

            // ---- PRMODECONT / PRMODE (A+D): ApplyPrimModeFront ----
            if (ad)
            {
                x.PatchRel32(toPrmodecont, x.Position);
                x.MovMem64(R15, Pk.PRMODECONT, R8);
                int primModeTail = x.JmpRel32Placeholder();
                x.PatchRel32(toPrmode, x.Position);
                // Ignored while PRMODECONT.AC is set; else PRMODE and PRIM's attribute bits.
                x.Mov64(RCX, R15, Pk.PRMODECONT);
                x.Test32Imm(RCX, 1);
                int ignored = x.JnzRel32Placeholder();
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0x7F8);
                x.MovMem64(R15, Pk.PRMODE, RAX);
                x.Mov64(RDX, R15, Pk.PRIM); x.And32Imm(RDX, 7); x.Or32RegReg(RDX, RAX);
                x.MovMem64(R15, Pk.PRIM, RDX);
                x.PatchRel32(ignored, x.Position);
                x.PatchRel32(primModeTail, x.Position);
                x.Mov64(RDX, RBX, Pk.Flags);
                x.MovMem8Imm8(RDX, Pk.FlagTarget, 1);
                x.MovMem8Imm8(RDX, Pk.FlagTextured, 1);
                x.MovMem8Imm8(RDX, Pk.FlagUntextured, 1);
                // R9 = the effective attribute source: PRIM (AC) or PRMODE.
                x.Mov64(RCX, R15, Pk.PRMODECONT);
                x.Test32Imm(RCX, 1);
                int fromPrim = x.JnzRel32Placeholder();
                x.Mov64(R9, R15, Pk.PRMODE);
                int attributesDone = x.JmpRel32Placeholder();
                x.PatchRel32(fromPrim, x.Position);
                x.Mov64(R9, R15, Pk.PRIM);
                x.PatchRel32(attributesDone, x.Position);
                // The context the next vertices use, and the UV mode.
                x.Mov64(RCX, RBX, Pk.Ctx);
                x.MovReg32Reg32(RAX, R9); x.Shr32Imm(RAX, 9); x.And32Imm(RAX, 1);
                x.Imul32RegRegImm32(RAX, RAX, Pk.CtxSize);
                x.Add64RegReg(RCX, RAX);
                x.MovMem64(RBX, Pk.CtxCur, RCX);
                x.Mov32(RAX, RCX, Pk.CtxOfx);
                x.MovMem32(RBX, Pk.Ofx, RAX);
                x.Mov32(RAX, RCX, Pk.CtxOfy);
                x.Mov64(RDX, R15, Pk.SMODE2); x.And32Imm(RDX, 3); x.Cmp32Imm(RDX, 3);
                int fieldPhase = x.JnzRel32Placeholder();
                x.And32Imm(RAX, ~0xF);
                x.PatchRel32(fieldPhase, x.Position);
                x.MovMem32(RBX, Pk.Ofy, RAX);
                x.MovReg32Reg32(RAX, R9); x.Shr32Imm(RAX, 8); x.And32Imm(RAX, 1);
                x.MovMem32(RBX, Pk.UseUV, RAX);
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // ---- TEX0: StoreTex0Front ----
            foreach ((int texEntry, int ctx) in new[] { (toTex01, 0), (toTex02, 1) })
            {
                x.PatchRel32(texEntry, x.Position);
                x.Mov64(RCX, RBX, Pk.Ctx);
                if (ctx == 1)
                    x.Add64Imm(RCX, Pk.CtxSize);
                // A CLUT load request (indexed PSM, CLD not 0/6/7) stays managed unless it
                // repeats the one the worker last received ([ClutElide]) with no IMAGE rows
                // in flight.
                x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 20); x.And32Imm(RAX, 0x3F);
                var notIndexed = new List<int>();
                var indexed = new List<int>();
                foreach (uint psm in new[] { GSPsm.PSMT8, GSPsm.PSMT4, GSPsm.PSMT8H, GSPsm.PSMT4HL, GSPsm.PSMT4HH })
                {
                    x.Cmp32Imm(RAX, (int)psm);
                    indexed.Add(x.JeRel32Placeholder());
                }
                notIndexed.Add(x.JmpRel32Placeholder());
                foreach (int j in indexed) x.PatchRel32(j, x.Position);
                x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 61);
                x.Cmp32Imm(RAX, 0); notIndexed.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RAX, 6); notIndexed.Add(x.JaeRel32Placeholder());
                x.CmpMem32Imm8(RBX, Pk.ImagePending, 0);
                exitRegister.Add(x.JnzRel32Placeholder());
                x.Mov64(RAX, RBX, Pk.ClutElide);
                x.Test64RegReg(RAX, RAX);
                exitRegister.Add(x.JeRel32Placeholder());
                x.MovReg64Imm64(RDX, unchecked((long)ClutRequestMask));
                x.And64RegReg(RDX, R8);
                x.Cmp64(RDX, RAX, 0);
                int sameRequest = x.JeRel32Placeholder();
                EmitNativeClutRequest(exitRegister);
                notIndexed.Add(x.JmpRel32Placeholder());
                x.PatchRel32(sameRequest, x.Position);
                foreach (int j in notIndexed) x.PatchRel32(j, x.Position);
                // The decode is a function of TEX0 alone: redone when the value changes
                // (or the texture still looks default). A rewrite of the value held, decoded,
                // changes no draw state.
                var held = new List<int>();
                x.Cmp64(R8, RCX, Pk.CtxField["TEX0"]);
                int decode = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(RCX, Pk.CtxField["TBP0"], 0); held.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RCX, Pk.CtxField["TW"], 0); held.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RCX, Pk.CtxField["TH"], 0); held.Add(x.JnzRel32Placeholder());
                x.PatchRel32(decode, x.Position);
                foreach ((string field, int shift, int mask) in new[] { ("TBP0", 0, 0x3FFF), ("TBW", 14, 0x3F), ("TPSM", 20, 0x3F),
                    ("TW", 26, 0xF), ("TH", 30, 0xF), ("TCC", 34, 1), ("TFX", 35, 3), ("CBP", 37, 0x3FFF), ("CPSM", 51, 0xF),
                    ("CSM", 55, 1), ("CSA", 56, 0x1F), ("CLD", 61, 7) })
                {
                    x.MovReg64Reg64(RAX, R8);
                    if (shift != 0) x.Shr64Imm(RAX, (byte)shift);
                    x.And32Imm(RAX, mask);
                    x.MovMem32(RCX, Pk.CtxField[field], RAX);
                }
                x.MovMem64(RCX, Pk.CtxField["TEX0"], R8);
                x.Mov64(RDX, RBX, Pk.Flags);
                x.MovMem8Imm8(RDX, Pk.FlagTextured, 1);
                foreach (int j in held) x.PatchRel32(j, x.Position);
                // TEX1.MTBA: SetTex0's MIPTBP1, from the texture as now decoded (held or new).
                {
                    var noMtba = new List<int>();
                    x.Mov64(RAX, RCX, Pk.CtxField["TEX1"]);
                    x.Test32Imm(RAX, 1 << 9); noMtba.Add(x.JzRel32Placeholder());
                    x.MovReg64Reg64(R10, RCX);                        // the context
                    x.Mov32(R9, R10, Pk.CtxField["TW"]);
                    x.Mov32(RDX, R10, Pk.CtxField["TPSM"]);
                    x.MovReg32Reg32(RAX, RDX);
                    x.And32Imm(RAX, 0x30);
                    x.Cmp32Imm(RAX, 0x30); noMtba.Add(x.JeRel32Placeholder());   // a depth format
                    x.Cmp32Imm(R9, 5); noMtba.Add(x.JbRel32Placeholder());
                    // R11D = GetMtbaBitsPerPixel(psm).
                    var bppDone = new List<int>();
                    x.MovReg32Imm32(R11, 32);
                    foreach ((uint psm, int bits) in new[] { (GSPsm.PSMCT16, 16), (GSPsm.PSMCT16S, 16), (GSPsm.PSMT8, 8), (GSPsm.PSMT4, 4) })
                    {
                        x.Cmp32Imm(RDX, (int)psm);
                        int other = x.JnzRel32Placeholder();
                        x.MovReg32Imm32(R11, bits);
                        bppDone.Add(x.JmpRel32Placeholder());
                        x.PatchRel32(other, x.Position);
                    }
                    foreach (int j in bppDone) x.PatchRel32(j, x.Position);
                    x.MovReg32Imm32(RAX, 9);
                    x.Cmp32Imm(R11, 32);
                    int wide = x.JaeRel32Placeholder();
                    x.MovReg32Imm32(RAX, 10);
                    x.PatchRel32(wide, x.Position);
                    x.Cmp32RegReg(R9, RAX); noMtba.Add(x.JaRel32Placeholder());   // TW > maxTex
                    // width = 1 << TW; BW = max(1, width >> 6); texSize = width * width * (bpp >> 2) >> 9.
                    x.MovReg32Reg32(RCX, R9);
                    x.MovReg32Imm32(RAX, 1);
                    x.Shl32Cl(RAX);
                    x.MovReg32Reg32(RDX, RAX);
                    x.Shr32Imm(RDX, 6);
                    x.Cmp32Imm(RDX, 1);
                    int bwOk = x.JaeRel32Placeholder();
                    x.MovReg32Imm32(RDX, 1);
                    x.PatchRel32(bwOk, x.Position);
                    x.MovReg32Reg32(R9, RAX);
                    x.Imul32RegReg(R9, RAX);
                    x.Shr32Imm(R11, 2);
                    x.Imul32RegReg(R9, R11);
                    x.Shr32Imm(R9, 9);
                    x.Mov32(R11, R10, Pk.CtxField["TBP0"]);           // bp
                    x.Xor32RegReg(R8, R8);                            // MIPTBP1
                    for (int level = 0; level < 3; level++)
                    {
                        // bp = (bp + texSize) & 0x3FFF; bw = max(bw >> 1, 1); texSize = max(texSize >> 2, 1).
                        x.Add32RegReg(R11, R9);
                        x.And32Imm(R11, 0x3FFF);
                        x.Shr32Imm(RDX, 1);
                        int bwKeep = x.JnzRel32Placeholder();
                        x.MovReg32Imm32(RDX, 1);
                        x.PatchRel32(bwKeep, x.Position);
                        if (level < 2)
                        {
                            x.Shr32Imm(R9, 2);
                            int sizeKeep = x.JnzRel32Placeholder();
                            x.MovReg32Imm32(R9, 1);
                            x.PatchRel32(sizeKeep, x.Position);
                        }
                        int bpShift = level == 0 ? 0 : level == 1 ? 20 : 40;
                        int bwShift = level == 0 ? 14 : level == 1 ? 34 : 54;
                        x.MovReg32Reg32(RAX, R11);
                        if (bpShift != 0) x.Shl64Imm(RAX, (byte)bpShift);
                        x.Or64RegReg(R8, RAX);
                        x.MovReg32Reg32(RAX, RDX);
                        x.Shl64Imm(RAX, (byte)bwShift);
                        x.Or64RegReg(R8, RAX);
                    }
                    x.MovMem64(R10, Pk.CtxField["MIPTBP1"], R8);
                    foreach (int j in noMtba) x.PatchRel32(j, x.Position);
                }
                if (!ad)
                    x.MovMem32Imm32(RBX, Pk.Prepared, 0);
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // 48 bytes [src+srcOff] -> [dst+dstOff] through XMM0..2.
            void Copy(X64Reg dst, int dstOff, X64Reg src, int srcOff)
            {
                x.MovdquLoad(0, src, srcOff); x.MovdquLoad(1, src, srcOff + 16); x.MovdquLoad(2, src, srcOff + 32);
                x.MovdquStore(dst, dstOff, 0); x.MovdquStore(dst, dstOff + 16, 1); x.MovdquStore(dst, dstOff + 32, 2);
            }
            // The vertex (XMM3..5) -> [dst+dstOff].
            void StoreV(X64Reg dst, int dstOff)
            {
                x.MovdquStore(dst, dstOff, 3); x.MovdquStore(dst, dstOff + 16, 4); x.MovdquStore(dst, dstOff + 32, 5);
            }
            // RAX = the next pending slot; PendCount++.
            void Slot()
            {
                x.Mov32(RAX, RBX, Pk.PendCount);
                x.Imul32RegRegImm32(RAX, RAX, Pk.PrimSize);
                x.Add64(RAX, RBX, Pk.Items);
                x.AddMem32Imm32(RBX, Pk.PendCount, 1);
                // The record eight ahead, for writing: the GS worker read these lines on its
                // own core, and taking them back at the first store stalled the store buffer.
                x.PrefetchW(RAX, 8 * Pk.PrimSize);
                x.PrefetchW(RAX, 8 * Pk.PrimSize + 64);
                x.PrefetchW(RAX, 8 * Pk.PrimSize + 128);
            }
            // A FIFO holding fewer vertices than the primitive needs takes this one as
            // head (count 0) or tail (count 1) and goes on.
            void Hold(bool withTail)
            {
                x.CmpMem32Imm8(RBP, Pk.PsCount, 0);
                int notEmpty = x.JnzRel32Placeholder();
                StoreV(RBP, Pk.PsHead);
                x.MovMem32Imm32(RBP, Pk.PsCount, 1);
                toAdvance.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notEmpty, x.Position);
                if (withTail)
                {
                    x.CmpMem32Imm8(RBP, Pk.PsCount, 1);
                    int notOne = x.JnzRel32Placeholder();
                    StoreV(RBP, Pk.PsTail);
                    x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                    toAdvance.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(notOne, x.Position);
                }
            }
            void SetDrew() => x.MovMem32Imm32(RBX, Pk.Drew, 1);
            void Kind(byte kind)
            {
                x.MovMem8Imm8(RAX, Pk.PrimKind, kind);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
            }

            // ---- before a vertex that completes an emitted primitive: R10D = type ----
            // EAX = the FIFO count this vertex meets (0 when the type changes); jumps to
            // the returned label list when the vertex completes nothing.
            List<int> EmitCompletesTest()
            {
                var none = new List<int>();
                x.Mov32(RAX, RBP, Pk.PsCount);
                x.Cmp32(R10, RBP, Pk.PsType);
                int sameType = x.JeRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.PatchRel32(sameType, x.Position);
                x.Cmp32Imm(R10, 0); int completes0 = x.JeRel32Placeholder();
                x.Cmp32Imm(R10, 6); int need1a = x.JeRel32Placeholder();
                x.Cmp32Imm(R10, 3); int need1b = x.JbRel32Placeholder();
                x.Cmp32Imm(R10, 6); none.Add(x.JaeRel32Placeholder());
                x.Cmp32Imm(RAX, 2); int completes2 = x.JgeRel32Placeholder();
                none.Add(x.JmpRel32Placeholder());
                x.PatchRel32(need1a, x.Position);
                x.PatchRel32(need1b, x.Position);
                x.Cmp32Imm(RAX, 1); int completes1 = x.JgeRel32Placeholder();
                none.Add(x.JmpRel32Placeholder());
                x.PatchRel32(completes0, x.Position);
                x.PatchRel32(completes1, x.Position);
                x.PatchRel32(completes2, x.Position);
                return none;
            }
            // Not prepared: unless this qword's prepare already failed, prepare here when
            // it would do nothing, or stop for the managed side; then a full batch stops.
            // Returns the jump taken when this qword's prepare failed (draw nothing).
            int EmitPrepareTest()
            {
                x.CmpMem32Imm8(RBX, Pk.Prepared, 0);
                int prepared = x.JnzRel32Placeholder();
                x.MovReg64Reg64(RCX, RSI);
                x.Sub64(RCX, RBX, Pk.Words);
                x.Shr64Imm(RCX, 4);
                x.Cmp32(RCX, RBX, Pk.PrepareFailedQ);
                int failedHere = x.JeRel32Placeholder();
                x.CmpMem32Imm8(RBX, Pk.FrameReady, 0);
                exitPrepare.Add(x.JeRel32Placeholder());
                x.CmpMem32Imm8(RBX, Pk.ImagePending, 0);
                exitPrepare.Add(x.JnzRel32Placeholder());
                x.Mov64(RCX, RBX, Pk.Flags);
                x.CmpMem8Imm8(RCX, Pk.FlagTarget, 0);
                exitPrepare.Add(x.JnzRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagApplied, 0);
                exitPrepare.Add(x.JeRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagLastUntextured, 0);
                exitPrepare.Add(x.JnzRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagTextured, 0);
                exitPrepare.Add(x.JnzRel32Placeholder());
                x.Mov64(RAX, RCX, Pk.FlagEpoch);
                x.Mov64(R11, RBX, Pk.Epoch);
                x.Cmp64(RAX, R11, 0);
                exitPrepare.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(RBX, Pk.Prepared, 1);
                x.PatchRel32(prepared, x.Position);
                x.Mov32(RAX, RBX, Pk.PendCount);
                x.Cmp32(RAX, RBX, Pk.PendCapacity);
                exitFull.Add(x.JeRel32Placeholder());
                return failedHere;
            }
            // XMM4 (Z Color Fog S) from XMM4.lane0 = Z, XMM5 (T Q U V), then run->V.
            void EmitVertexAttributes(bool storeV = true)
            {
                // Scalar on purpose: the register bodies have just stored these fields 4 and 8
                // bytes at a time, and a 16-byte load across them misses store forwarding
                // (measured: 268 -> 376 ns per 32-vertex kick).
                x.Mov64(RAX, R15, Pk.RGBAQ);
                x.Pinsrd(4, RAX, 1);
                x.Mov32(RCX, R15, Pk.FOG); x.And32Imm(RCX, 0xFF);
                x.Pinsrd(4, RCX, 2);
                x.Shr64Imm(RAX, 32);
                x.Cmp32Imm(RAX, 0);
                int qSet = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 0x3F800000);
                x.PatchRel32(qSet, x.Position);
                x.Mov64(RCX, R15, Pk.ST);
                x.Pinsrd(4, RCX, 3);
                x.Shr64Imm(RCX, 32);
                x.MovdXmmFromReg32(5, RCX);
                x.Pinsrd(5, RAX, 1);
                x.Mov64(RAX, R15, Pk.UV);
                x.MovReg32Reg32(RCX, RAX); x.And32Imm(RCX, 0x3FFF); x.Pinsrd(5, RCX, 2);
                x.Shr32Imm(RAX, 16); x.And32Imm(RAX, 0x3FFF); x.Pinsrd(5, RAX, 3);
                if (storeV)
                {
                    x.MovdquStore(RBX, V, 3); x.MovdquStore(RBX, V + 16, 4); x.MovdquStore(RBX, V + 32, 5);
                }
            }

            // ---- the four vertex registers (PACKED) ----
            if (!ad)
            {
                foreach ((int vertexEntry, bool skip, bool fogged) in new[] { (toVertex[0], false, false), (toVertex[1], false, true), (toVertex[2], true, false), (toVertex[3], true, true) })
                {
                    x.PatchRel32(vertexEntry, x.Position);
                    x.Mov32(R10, RBX, Pk.PrimType);
                    if (skip)
                    {
                        x.MovReg32Imm32(RDX, 2);            // XYZ3/XYZF3 never draw (EDX = 2)
                    }
                    else
                    {
                        // EDX = emit (ADC clear). Before anything is written, a primitive this
                        // vertex completes either may be queued or stops the kernel.
                        x.MovReg64Reg64(RDX, R9); x.Shr64Imm(RDX, 47); x.And32Imm(RDX, 1); x.Xor32Imm(RDX, 1);
                        x.Cmp32Imm(RDX, 0);
                        int noEmit = x.JeRel32Placeholder();
                        List<int> noComplete = EmitCompletesTest();
                        int failedHere = EmitPrepareTest();
                        x.PatchRel32(failedHere, x.Position);
                        x.PatchRel32(noEmit, x.Position);
                        foreach (int j in noComplete) x.PatchRel32(j, x.Position);
                    }

                    // The vertex, in XMM3 (X Y FixedX FixedY), XMM4 (Z Color Fog S), XMM5 (T Q U V).
                    x.MovqXmmFromReg64(0, R8);
                    x.MovReg64Imm64(RCX, (long)XyMask);
                    x.PandMem(0, RCX, 0);
                    x.MovqLoad(1, RBX, Pk.Ofx);
                    x.Psubd(0, 1);
                    x.MovdquReg(3, 0);
                    x.PsradImm(3, 4);
                    x.Punpcklqdq(3, 0);
                    if (!fogged)
                    {
                        x.MovdXmmFromReg32(4, R9);
                    }
                    else
                    {
                        x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 4); x.And32Imm(RAX, 0xFFFFFF);
                        x.MovdXmmFromReg32(4, RAX);
                        x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                        x.MovMem64(R15, Pk.FOG, RAX);
                    }
                    EmitVertexAttributes();
                    toFifo.Add(x.JmpRel32Placeholder());
                }
            }

            // ---- the four vertex registers (A+D): AcceptVertex ----
            if (ad)
            {
                foreach ((int vertexEntry, bool skip, bool fogged) in new[] { (toVertex[0], false, false), (toVertex[1], false, true), (toVertex[2], true, false), (toVertex[3], true, true) })
                {
                    x.PatchRel32(vertexEntry, x.Position);
                    x.Mov32(R10, RBX, Pk.PrimType);
                    if (!skip)
                    {
                        // An emitted primitive this vertex completes: its frame base recorded
                        // (else stop to mark it), then prepared and room in the batch.
                        List<int> noComplete = EmitCompletesTest();
                        x.Mov64(RCX, RBX, Pk.CtxCur);
                        x.CmpMem32Imm8(RCX, Pk.CtxField["FBW"], 0);
                        int noFrame = x.JeRel32Placeholder();
                        x.Mov32(RAX, RCX, Pk.CtxField["FBP"]);
                        x.Shl32Imm(RAX, 13);
                        x.And32Imm(RAX, 0x3FFFFF);
                        x.Cmp32(RAX, RBX, Pk.LastBase);
                        exitMark.Add(x.JnzRel32Placeholder());
                        x.PatchRel32(noFrame, x.Position);
                        int failedHere = EmitPrepareTest();
                        x.PatchRel32(failedHere, x.Position);
                        foreach (int j in noComplete) x.PatchRel32(j, x.Position);
                    }

                    // X | Y << 16 | Z << 32 (XYZF: Z 24 bits, F at 56).
                    x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, 0xFFFF); x.Sub32(RAX, RBX, Pk.Ofx);
                    x.MovReg32Reg32(RCX, RAX); x.Sar32Imm(RCX, 4);
                    x.MovdXmmFromReg32(3, RCX);
                    x.Pinsrd(3, RAX, 2);
                    x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 16); x.Sub32(RAX, RBX, Pk.Ofy);
                    x.MovReg32Reg32(RCX, RAX); x.Sar32Imm(RCX, 4);
                    x.Pinsrd(3, RCX, 1);
                    x.Pinsrd(3, RAX, 3);
                    x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 32);
                    if (fogged)
                    {
                        x.And32Imm(RAX, 0xFFFFFF);
                        x.MovReg64Reg64(RCX, R8); x.Shr64Imm(RCX, 56);
                        x.MovMem64(R15, Pk.FOG, RCX);
                    }
                    x.MovdXmmFromReg32(4, RAX);
                    EmitVertexAttributes();
                    x.MovReg32Imm32(RDX, skip ? 0 : 1);
                    toFifo.Add(x.JmpRel32Placeholder());
                }
            }

            // ---- the vertex FIFO: EDX = 1 emit, 0 ADC set, 2 XYZ3/XYZF3; R10D = primitive type ----
            if (!ad)
            {
                int fifo = x.Position;
                foreach (int j in toFifo) x.PatchRel32(j, fifo);
                // R9D = drawn-if-completing = emit && prepared.
                x.Mov32(R9, RBX, Pk.Prepared);
                x.And32RegReg(R9, RDX);
                x.Cmp32(R10, RBP, Pk.PsType);
                int typeOk = x.JeRel32Placeholder();
                x.MovMem32(RBP, Pk.PsType, R10);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.MovMem32Imm32(RBP, Pk.PsStripParity, 0);
                x.MovMem32Imm32(RBP, Pk.PsFanCount, 0);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                x.PatchRel32(typeOk, x.Position);

                var typeEntries = new int[7];
                for (int t = 0; t < 7; t++)
                {
                    x.Cmp32Imm(R10, t);
                    typeEntries[t] = x.JeRel32Placeholder();
                }
                // Type 7: nothing assembles.
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Point.
                x.PatchRel32(typeEntries[0], x.Position);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 0);
                StoreV(RAX, Pk.PrimA); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                SetDrew();
                toAdvance.Add(x.JmpRel32Placeholder());

                // Line list.
                x.PatchRel32(typeEntries[1], x.Position);
                Hold(false);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 1);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                SetDrew();
                toAdvance.Add(x.JmpRel32Placeholder());

                // Line strip.
                x.PatchRel32(typeEntries[2], x.Position);
                Hold(false);
                x.Cmp32Imm(R9, 0);
                int stripLineSkip = x.JeRel32Placeholder();
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 1);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                SetDrew();
                x.PatchRel32(stripLineSkip, x.Position);
                StoreV(RBP, Pk.PsHead);
                x.MovMem32Imm32(RBP, Pk.PsCount, 1);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Triangle list.
                x.PatchRel32(typeEntries[3], x.Position);
                Hold(true);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(RDX, 1);
                int listEmit = x.JeRel32Placeholder();
                x.Cmp32Imm(RDX, 2);
                toAdvance.Add(x.JeRel32Placeholder());     // an XYZ3/XYZF3 triangle is not drawn
                SetDrew();                                   // an ADC triangle still counts as drawn
                toAdvance.Add(x.JmpRel32Placeholder());
                x.PatchRel32(listEmit, x.Position);
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 2);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                SetDrew();
                toAdvance.Add(x.JmpRel32Placeholder());

                // Triangle strip and fan: the renderer holds A and B except on a (re)start.
                foreach (bool strip in new[] { true, false })
                {
                    x.PatchRel32(typeEntries[strip ? 4 : 5], x.Position);
                    Hold(true);
                    int counter = strip ? Pk.PsStripParity : Pk.PsFanCount;
                    // ECX = odd (strip), R11D = first, then counter++.
                    x.Mov32(RCX, RBP, counter);
                    x.MovReg32Reg32(R11, RCX);
                    if (strip) x.And32Imm(RCX, 1); else x.Xor32RegReg(RCX, RCX);
                    x.Cmp32Imm(R11, 0);
                    x.SetccReg8(0x94, R11);                     // sete: counter == 0
                    x.Movzx32FromMem8(RAX, RBP, Pk.PsRestart);
                    x.Or32RegReg(R11, RAX);
                    x.Movzx32FromReg8(R11, R11);
                    x.AddMem32Imm32(RBP, counter, 1);
                    x.Cmp32Imm(R9, 0);
                    int notDrawn = x.JeRel32Placeholder();
                    Slot();
                    x.MovMem8Imm8(RAX, Pk.PrimKind, (byte)(strip ? 4 : 5));
                    StoreV(RAX, Pk.PrimC);
                    x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                    if (strip) x.MovMem8FromReg8(RAX, Pk.PrimOdd, RCX);
                    x.Cmp32Imm(R11, 0);
                    int carried = x.JeRel32Placeholder();
                    // (Re)start: all three vertices, first = true.
                    Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail);
                    x.MovMem8Imm8(RAX, Pk.PrimFirst, 1);
                    if (!strip) x.MovMem8Imm8(RAX, Pk.PrimOdd, 0);
                    x.PatchRel32(carried, x.Position);
                    SetDrew();
                    x.PatchRel32(notDrawn, x.Position);
                    if (strip) Copy(RBP, Pk.PsHead, RBP, Pk.PsTail);
                    StoreV(RBP, Pk.PsTail);
                    x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                    // restart = !drawn
                    x.MovReg32Reg32(RAX, R9);
                    x.Xor32Imm(RAX, 1);
                    x.MovMem8FromReg8(RBP, Pk.PsRestart, RAX);
                    toAdvance.Add(x.JmpRel32Placeholder());
                }

                // Sprite: A takes the second vertex's Q in STQ mode.
                x.PatchRel32(typeEntries[6], x.Position);
                Hold(false);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 3);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                x.CmpMem32Imm8(RBX, Pk.UseUV, 0);
                int uvMode = x.JnzRel32Placeholder();
                x.Pextrd(RCX, 5, 1);
                x.MovMem32(RAX, Pk.PrimA + Pk.VQ, RCX);
                x.PatchRel32(uvMode, x.Position);
                SetDrew();
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // ---- the A+D vertex FIFO (PrimitiveStream.Push): EDX = 1 emit, 0 XYZ3/XYZF3;
            //      R10D = primitive type. Strips and fans queue plain triangles. ----
            if (ad)
            {
                int fifo = x.Position;
                foreach (int j in toFifo) x.PatchRel32(j, fifo);
                // R9D = prepared (may be queued).
                x.Mov32(R9, RBX, Pk.Prepared);
                x.Cmp32(R10, RBP, Pk.PsType);
                int typeOk = x.JeRel32Placeholder();
                x.MovMem32(RBP, Pk.PsType, R10);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.MovMem32Imm32(RBP, Pk.PsStripParity, 0);
                x.MovMem32Imm32(RBP, Pk.PsFanCount, 0);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                x.PatchRel32(typeOk, x.Position);

                var typeEntries = new int[7];
                for (int t = 0; t < 7; t++)
                {
                    x.Cmp32Imm(R10, t);
                    typeEntries[t] = x.JeRel32Placeholder();
                }
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                toAdvance.Add(x.JmpRel32Placeholder());

                // An emitted primitive is drawn: the frame is dirty, and the next one is
                // prepared on its own (VkSubmit*).
                void Drawn()
                {
                    SetDrew();
                    x.MovMem32Imm32(RBX, Pk.Prepared, 0);
                }

                // Point.
                x.PatchRel32(typeEntries[0], x.Position);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(RDX, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Drawn();
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                Kind(0);
                StoreV(RAX, Pk.PrimA); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Line list.
                x.PatchRel32(typeEntries[1], x.Position);
                Hold(false);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(RDX, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Drawn();
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                Kind(1);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Line strip.
                x.PatchRel32(typeEntries[2], x.Position);
                Hold(false);
                x.Cmp32Imm(RDX, 0);
                int lineStripHold = x.JeRel32Placeholder();
                Drawn();
                x.Cmp32Imm(R9, 0);
                int lineStripSkip = x.JeRel32Placeholder();
                Slot();
                Kind(1);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.PatchRel32(lineStripHold, x.Position);
                x.PatchRel32(lineStripSkip, x.Position);
                StoreV(RBP, Pk.PsHead);
                x.MovMem32Imm32(RBP, Pk.PsCount, 1);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Triangle list.
                x.PatchRel32(typeEntries[3], x.Position);
                Hold(true);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(RDX, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Drawn();
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                Kind(2);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail); StoreV(RAX, Pk.PrimC);
                toAdvance.Add(x.JmpRel32Placeholder());

                // Triangle strip (odd: A and B swapped) and fan.
                foreach (bool strip in new[] { true, false })
                {
                    x.PatchRel32(typeEntries[strip ? 4 : 5], x.Position);
                    Hold(true);
                    StoreV(RBP, Pk.PsNext);
                    int counter = strip ? Pk.PsStripParity : Pk.PsFanCount;
                    x.Mov32(RCX, RBP, counter);
                    x.And32Imm(RCX, 1);                          // odd (strip)
                    x.AddMem32Imm32(RBP, counter, 1);
                    x.Cmp32Imm(RDX, 0);
                    int notEmitted = x.JeRel32Placeholder();
                    Drawn();
                    x.Cmp32Imm(R9, 0);
                    int notQueued = x.JeRel32Placeholder();
                    Slot();
                    Kind(2);
                    StoreV(RAX, Pk.PrimC);
                    if (strip)
                    {
                        x.Cmp32Imm(RCX, 0);
                        int even = x.JeRel32Placeholder();
                        Copy(RAX, Pk.PrimA, RBP, Pk.PsTail); Copy(RAX, Pk.PrimB, RBP, Pk.PsHead);
                        int queued = x.JmpRel32Placeholder();
                        x.PatchRel32(even, x.Position);
                        Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail);
                        x.PatchRel32(queued, x.Position);
                    }
                    else
                    {
                        Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail);
                    }
                    x.PatchRel32(notEmitted, x.Position);
                    x.PatchRel32(notQueued, x.Position);
                    if (strip) Copy(RBP, Pk.PsHead, RBP, Pk.PsTail);
                    StoreV(RBP, Pk.PsTail);
                    x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                    x.MovMem8Imm8(RBP, Pk.PsRestart, 1);
                    toAdvance.Add(x.JmpRel32Placeholder());
                }

                // Sprite: A takes the second vertex's Q in STQ mode.
                x.PatchRel32(typeEntries[6], x.Position);
                Hold(false);
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.Cmp32Imm(RDX, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Drawn();
                x.Cmp32Imm(R9, 0);
                toAdvance.Add(x.JeRel32Placeholder());
                Slot();
                Kind(3);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); StoreV(RAX, Pk.PrimB); StoreV(RAX, Pk.PrimC);
                x.CmpMem32Imm8(RBX, Pk.UseUV, 0);
                int uvMode = x.JnzRel32Placeholder();
                x.Pextrd(RCX, 5, 1);
                x.MovMem32(RAX, Pk.PrimA + Pk.VQ, RCX);
                x.PatchRel32(uvMode, x.Position);
                toAdvance.Add(x.JmpRel32Placeholder());
            }

            // ---- the steady-state strip iteration (PACKED) ----
            // A whole register-list iteration -- the list one of the patterns, the run at its
            // first register, prepared, room in the batch, a triangle strip whose FIFO holds two
            // vertices of the same type, and the XYZ2 with ADC clear -- does exactly what the
            // generic dispatch does register by register, without the dispatch, the completes
            // and prepare tests, the type switch and the FIFO's hold. Anything else falls
            // through to the dispatch.
            void EmitSteadyStrip(int top)
            {
                // Every test comes before the first write: past them the iteration commits.
                var generic = new List<int>();
                var declines = new List<(int Reason, int Jump)>();
                void Decline(int reason, int jump) => declines.Add((reason, jump));
                x.Test64RegReg(R13, R13); Decline(0, x.JnzRel32Placeholder());
                x.Mov32(RAX, RBX, Pk.PrimType);
                x.Cmp32Imm(RAX, 3); Decline(1, x.JbRel32Placeholder());
                x.Cmp32Imm(RAX, 5); Decline(1, x.JaRel32Placeholder());
                x.Cmp32(RAX, RBP, Pk.PsType); Decline(2, x.JnzRel32Placeholder());
                x.Mov32(RAX, X64Reg.RSP, 0);
                x.Cmp32Imm(RAX, 0); Decline(3, x.JeRel32Placeholder());
                int patternKnown = x.JgRel32Placeholder();
                EmitPattern();
                x.Cmp32Imm(RAX, 0); Decline(3, x.JeRel32Placeholder());
                x.PatchRel32(patternKnown, x.Position);
                x.MovReg32Reg32(R10, RAX);                   // the pattern, to the vertex
                x.MovReg64Reg64(RCX, RDI);
                x.Sub64RegReg(RCX, RSI);
                x.Shr64Imm(RCX, 4);
                x.Cmp32RegReg(RCX, R14); Decline(4, x.JbRel32Placeholder());
                // The vertex register is the list's last qword. With ADC (bit 47 of its high
                // half) set it draws nothing wherever it lands: no prepare, no batch room.
                x.MovReg32Reg32(RCX, R14);
                x.Shl32Imm(RCX, 4);
                x.Add64RegReg(RCX, RSI);
                x.Mov64(RDX, RCX, -8);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                int adcHolds = x.JnzRel32Placeholder();
                // A vertex the FIFO holds draws nothing; the third draws: prepared (or a
                // prepare that would do nothing, as EmitPrepareTest's) and room in the batch.
                x.Mov32(RAX, RBP, Pk.PsCount);
                x.Cmp32Imm(RAX, 2);
                int holds = x.JbRel32Placeholder();
                Decline(5, x.JaRel32Placeholder());
                x.CmpMem32Imm8(RBX, Pk.Prepared, 0);
                int prepared = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, R14);
                x.Shl32Imm(RCX, 4);
                x.Add64RegReg(RCX, RSI);
                x.Sub64(RCX, RBX, Pk.Words);
                x.Shr64Imm(RCX, 4);
                x.Sub32Imm(RCX, 1);                          // the vertex register's qword
                x.Cmp32(RCX, RBX, Pk.PrepareFailedQ); Decline(6, x.JeRel32Placeholder());
                x.CmpMem32Imm8(RBX, Pk.FrameReady, 0); Decline(7, x.JeRel32Placeholder());
                x.CmpMem32Imm8(RBX, Pk.ImagePending, 0); Decline(8, x.JnzRel32Placeholder());
                x.Mov64(RCX, RBX, Pk.Flags);
                x.CmpMem8Imm8(RCX, Pk.FlagTarget, 0); Decline(9, x.JnzRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagApplied, 0); Decline(10, x.JeRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagLastUntextured, 0); Decline(11, x.JnzRel32Placeholder());
                x.CmpMem8Imm8(RCX, Pk.FlagTextured, 0); Decline(12, x.JnzRel32Placeholder());
                x.Mov64(RAX, RCX, Pk.FlagEpoch);
                x.Mov64(R11, RBX, Pk.Epoch);
                x.Cmp64(RAX, R11, 0); Decline(13, x.JnzRel32Placeholder());
                x.MovMem32Imm32(RBX, Pk.Prepared, 1);
                x.PatchRel32(prepared, x.Position);
                x.Mov32(RAX, RBX, Pk.PendCount);
                x.Cmp32(RAX, RBX, Pk.PendCapacity); Decline(14, x.JaeRel32Placeholder());
                x.PatchRel32(holds, x.Position);
                x.PatchRel32(adcHolds, x.Position);
                int checksDone = x.Position;
                // An iteration that drew (strip or fan) leaves its successor with the same list,
                // pattern (R10D), type and FIFO type, the FIFO at two vertices and the batch
                // prepared: that one re-tests only the run's room, its ADC and the batch room.
                var toNext = new List<int>();

                // A triangle strip with its FIFO full and its batch prepared runs on in the lean
                // loop for this list (EmitLeanStrip) until the run, the batch or the strip ends.
                x.CmpMem32Imm8(RBX, Pk.PrimType, 4);
                int notLean = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(RBP, Pk.PsCount, 2);
                int notLean2 = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(RBX, Pk.Prepared, 0);
                int notLean3 = x.JeRel32Placeholder();
                x.MovReg32Reg32(RAX, R10);
                x.Shr32Imm(RAX, 16);
                x.Shl32Imm(RAX, 3);
                x.MovReg64Imm64(RCX, (long)LeanStripTable);
                x.Add64RegReg(RCX, RAX);
                x.JmpMem(RCX, 0);
                x.PatchRel32(notLean, x.Position);
                x.PatchRel32(notLean2, x.Position);
                x.PatchRel32(notLean3, x.Position);
                // The registers before the vertex, in list order: the body for this list.
                x.MovReg32Reg32(RAX, R10);
                x.Shr32Imm(RAX, 16);
                x.Shl32Imm(RAX, 3);
                x.MovReg64Imm64(RCX, (long)SteadyBodyTable);
                x.Add64RegReg(RCX, RAX);
                x.JmpMem(RCX, 0);
                var bodiesDone = new List<int>();
                for (int count = 1; count <= 3; count++)
                {
                    int combos = count == 1 ? 5 : count == 2 ? 25 : 125;
                    int bodyBase = count == 1 ? 0 : count == 2 ? 5 : 30;
                    for (int combo = 0; combo < combos; combo++)
                    {
                        steadyBodies[bodyBase + combo] = x.Position;
                        EmitSteadyBody(count, combo);
                        bodiesDone.Add(x.JmpRel32Placeholder());
                    }
                }
                foreach (int k in bodiesDone) x.PatchRel32(k, x.Position);

                // The vertex qword: past it, RSI is the next iteration.
                x.MovReg32Reg32(RCX, R14);
                x.Shl32Imm(RCX, 4);
                x.Add64RegReg(RSI, RCX);
                x.Mov64(R8, RSI, -16); x.Mov64(R9, RSI, -8);
                // The vertex, in XMM3 (X Y FixedX FixedY), XMM4 (Z Color Fog S), XMM5 (T Q U V):
                // X and Y less the offsets (Ofx, Ofy adjacent), then shifted copies below them.
                x.MovqLoad(0, RSI, -16);
                x.MovReg64Imm64(RCX, (long)XyMask);
                x.PandMem(0, RCX, 0);
                x.MovqLoad(1, RBX, Pk.Ofx);
                x.Psubd(0, 1);
                x.MovdquReg(3, 0);
                x.PsradImm(3, 4);
                x.Punpcklqdq(3, 0);
                x.Test32Imm(R10, 2);
                int plainZ = x.JzRel32Placeholder();
                // XYZF2: Z is 24 bits, F goes to FOG.
                x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 4); x.And32Imm(RAX, 0xFFFFFF);
                x.MovdXmmFromReg32(4, RAX);
                x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                x.MovMem64(R15, Pk.FOG, RAX);
                int zDone = x.JmpRel32Placeholder();
                x.PatchRel32(plainZ, x.Position);
                x.MovdXmmFromReg32(4, R9);
                x.PatchRel32(zDone, x.Position);
                EmitVertexAttributes();

                // The strip FIFO: hold the first two, draw from the third (the generic strip
                // path with drawn = 1).
                x.Mov32(RAX, RBP, Pk.PsCount);
                x.Cmp32Imm(RAX, 1);
                int hold0 = x.JbRel32Placeholder();
                int hold1 = x.JeRel32Placeholder();
                // A list or a fan (the generic paths' FIFO, field for field).
                x.Mov32(RAX, RBX, Pk.PrimType);
                x.Cmp32Imm(RAX, 4);
                int isStrip = x.JeRel32Placeholder();
                x.Mov64(RDX, RSI, -8);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                int adcNoDraw = x.JnzRel32Placeholder();
                x.Cmp32Imm(RAX, 3);
                int isFan = x.JnzRel32Placeholder();
                // List: the third draws all three; the FIFO empties.
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 2);
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail); StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0); x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                SetDrew();
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                // Fan: draws from the third on, the head kept; (re)start = all three.
                x.PatchRel32(isFan, x.Position);
                x.Mov32(R11, RBP, Pk.PsFanCount);
                x.Cmp32Imm(R11, 0);
                x.SetccReg8(0x94, R11);                     // sete: counter == 0
                x.Movzx32FromMem8(RAX, RBP, Pk.PsRestart);
                x.Or32RegReg(R11, RAX);
                x.Movzx32FromReg8(R11, R11);
                x.AddMem32Imm32(RBP, Pk.PsFanCount, 1);
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 5);
                StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                x.Cmp32Imm(R11, 0);
                int fanCarried = x.JeRel32Placeholder();
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail);
                x.MovMem8Imm8(RAX, Pk.PrimFirst, 1);
                x.MovMem8Imm8(RAX, Pk.PrimOdd, 0);
                x.PatchRel32(fanCarried, x.Position);
                SetDrew();
                StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                toNext.Add(x.JmpRel32Placeholder());
                // ADC: a list's FIFO empties, the triangle counted as drawn (as the generic
                // list path); a fan counts on, takes the vertex as tail, restarts.
                x.PatchRel32(adcNoDraw, x.Position);
                x.Cmp32Imm(RAX, 3);
                int adcFan = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RBP, Pk.PsCount, 0);
                SetDrew();
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(adcFan, x.Position);
                x.AddMem32Imm32(RBP, Pk.PsFanCount, 1);
                StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(isStrip, x.Position);
                // ADC past the first two: the strip moves on (parity counted, the FIFO
                // shifted) without a triangle, and the next drawn one restarts.
                x.Mov64(RDX, RSI, -8);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                int drawsThis = x.JzRel32Placeholder();
                x.AddMem32Imm32(RBP, Pk.PsStripParity, 1);
                Copy(RBP, Pk.PsHead, RBP, Pk.PsTail);
                StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(drawsThis, x.Position);
                x.Mov32(RCX, RBP, Pk.PsStripParity);
                x.MovReg32Reg32(R11, RCX);
                x.And32Imm(RCX, 1);
                x.Cmp32Imm(R11, 0);
                x.SetccReg8(0x94, R11);                     // sete: counter == 0
                x.Movzx32FromMem8(RAX, RBP, Pk.PsRestart);
                x.Or32RegReg(R11, RAX);
                x.Movzx32FromReg8(R11, R11);
                x.AddMem32Imm32(RBP, Pk.PsStripParity, 1);
                Slot();
                x.MovMem8Imm8(RAX, Pk.PrimKind, 4);
                StoreV(RAX, Pk.PrimC);
                x.MovMem8Imm8(RAX, Pk.PrimFirst, 0);
                x.MovMem8FromReg8(RAX, Pk.PrimOdd, RCX);
                x.Cmp32Imm(R11, 0);
                int carried = x.JeRel32Placeholder();
                Copy(RAX, Pk.PrimA, RBP, Pk.PsHead); Copy(RAX, Pk.PrimB, RBP, Pk.PsTail);
                x.MovMem8Imm8(RAX, Pk.PrimFirst, 1);
                x.PatchRel32(carried, x.Position);
                SetDrew();
                Copy(RBP, Pk.PsHead, RBP, Pk.PsTail); StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                toNext.Add(x.JmpRel32Placeholder());
                x.PatchRel32(hold0, x.Position);
                StoreV(RBP, Pk.PsHead);
                x.MovMem32Imm32(RBP, Pk.PsCount, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(hold1, x.Position);
                StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.PatchRel32(x.JmpRel32Placeholder(), top);

                // The next iteration after a drawn one (the tests above, less those it settled).
                foreach (int j in toNext) x.PatchRel32(j, x.Position);
                x.MovReg64Reg64(RCX, RDI);
                x.Sub64RegReg(RCX, RSI);
                x.Shr64Imm(RCX, 4);
                x.Cmp32RegReg(RCX, R14); Decline(4, x.JbRel32Placeholder());
                x.MovReg32Reg32(RCX, R14);
                x.Shl32Imm(RCX, 4);
                x.Add64RegReg(RCX, RSI);
                x.Mov64(RDX, RCX, -8);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), checksDone);
                x.Mov32(RAX, RBX, Pk.PendCount);
                x.Cmp32(RAX, RBX, Pk.PendCapacity); Decline(14, x.JaeRel32Placeholder());
                x.PatchRel32(x.JmpRel32Placeholder(), checksDone);

                for (int count = 1; count <= 3; count++)
                {
                    int combos = count == 1 ? 5 : count == 2 ? 25 : 125;
                    int bodyBase = count == 1 ? 0 : count == 2 ? 5 : 30;
                    for (int combo = 0; combo < combos; combo++)
                    {
                        leanBodies[bodyBase + combo] = x.Position;
                        EmitLeanStrip(count, combo, top);
                    }
                }
                foreach (var d in declines) x.PatchRel32(d.Jump, x.Position);
                foreach (int k in generic) x.PatchRel32(k, x.Position);
            }
            // The registers before the vertex for a steady list (count of them, combo = their
            // codes in base 5: 0 NOP, 1 RGBAQ, 2 ST, 3 UV, 4 FOG), RSI the iteration's first qword.
            // gatherInXmm14: the caller holds RgbaqGather in XMM14 (the lean strip), so the
            // RGBAQ shuffle takes it from there instead of loading its address.
            void EmitSteadyBody(int count, int combo, bool gatherInXmm14 = false)
            {
                int rest = combo;
                // EmitPackedSt leaves the Q bits it stored in EAX (upper half clear): an RGBAQ
                // after it, with only NOP slots between, takes Q from there.
                bool qInRax = false;
                for (int k = 0; k < count; k++)
                {
                    int code = rest % 5; rest /= 5;
                    if (code == 1)
                    {
                        // RGBAQ: the four low bytes gathered, Q from the last ST.
                        x.MovdquLoad(0, RSI, 16 * k);
                        if (gatherInXmm14)
                            x.Pshufb(0, 14);
                        else
                        {
                            x.MovReg64Imm64(RCX, (long)RgbaqGather);
                            x.PshufbMem(0, RCX, 0);
                        }
                        if (qInRax)
                        {
                            x.MovdReg32FromXmm(RCX, 0);
                            x.Shl64Imm(RAX, 32);
                            x.Or64RegReg(RAX, RCX);
                        }
                        else
                        {
                            x.MovdReg32FromXmm(RAX, 0);
                            x.Mov32(RCX, R15, Pk.PackedQBits);
                            x.Shl64Imm(RCX, 32);
                            x.Or64RegReg(RAX, RCX);
                        }
                        x.MovMem64(R15, Pk.RGBAQ, RAX);
                        qInRax = false;
                    }
                    else if (code == 2)
                    {
                        x.Mov64(R8, RSI, 16 * k); x.Mov64(R9, RSI, 16 * k + 8);
                        EmitPackedSt();
                        qInRax = true;
                    }
                    else if (code == 3)
                    {
                        x.Mov64(R8, RSI, 16 * k);
                        EmitPackedUv();
                        qInRax = false;
                    }
                    else if (code == 4)
                    {
                        qInRax = false;
                        x.Mov64(RAX, RSI, 16 * k + 8);
                        x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                        x.MovMem64(R15, Pk.FOG, RAX);
                    }
                }
            }

            // ---- the lean strip loop for ST + RGBAQ (either order) + the vertex, unrolled ----
            // EmitLeanStrip's loop for the common list, field for field, with the strip FIFO's
            // head, tail and the vertex being built in three XMM triples whose roles rotate: three
            // copies of the body, each with its own assignment (head, tail, new) = (S[c],
            // S[c+1], S[c+2]); a vertex that moves the strip on (drawn or ADC) continues in the
            // next copy instead of moving six registers. Each copy has two loop heads: N (the
            // last vertex is still the "new" triple: on entry, after a held one) and R (after a
            // rotation: the last vertex is the tail), so every exit writes V from where it is.
            // Also per vertex: one load of the vertex qword serves both ADC tests (BT), the run's
            // end is one compare (RDI is kept one iteration short of it), and the batch slot is
            // a running pointer (R12).
            void EmitLeanStripRot(int count, int combo, int top)
            {
                int code0 = combo % 5;
                int kSt = code0 == 2 ? 0 : 1, kRgbaq = 1 - kSt;
                int stride = count + 1;
                int iter = stride * 16;
                // ST first: Q is the vertex's own, and ST, Q, the colour and the fog of the GS
                // registers are the last vertex's, stored on the way out only.
                bool late = kSt == 0;
                if (Pk.PrimOdd != Pk.PrimKind + 1 || Pk.PrimFirst != Pk.PrimKind + 2 ||
                    (Pk.PrimC < Pk.PrimKind + 4 && Pk.PrimC + 48 > Pk.PrimKind) ||
                    (Pk.PrimA < Pk.PrimKind + 4 && Pk.PrimA + 48 > Pk.PrimKind) ||
                    (Pk.PrimB < Pk.PrimKind + 4 && Pk.PrimB + 48 > Pk.PrimKind))
                    throw new System.InvalidOperationException("VkPendingPrim: Kind/Odd/First are not one free dword");
                void BtR9(int bit)                                       // bt r9, imm8
                {
                    x.Code.Add(0x49); x.Code.Add(0x0F); x.Code.Add(0xBA); x.Code.Add(0xE1); x.Code.Add((byte)bit);
                }
                x.SubRspImm32(192);
                x.MovMem64(X64Reg.RSP, 160, R14);
                for (int k = 0; k < 6; k++) x.MovdquStore(X64Reg.RSP, 16 * k, (byte)(6 + k));
                x.MovMem64(X64Reg.RSP, 96, R12);
                x.MovMem64(X64Reg.RSP, 104, R13);
                x.MovdquStore(X64Reg.RSP, 112, 12);
                x.MovdquStore(X64Reg.RSP, 128, 13);
                x.MovdquStore(X64Reg.RSP, 144, 14);
                x.MovdquStore(X64Reg.RSP, 176, 15);
                x.MovReg64Imm64(RCX, (long)XyMask);
                x.MovdquLoad(13, RCX, 0);
                x.MovReg64Imm64(RCX, (long)RgbaqGather);
                x.MovdquLoad(14, RCX, 0);
                // XMM15 = the XY offset, EDX = the fog a vertex without its own takes.
                x.MovqLoad(15, RBX, Pk.Ofx);
                x.Movzx32FromMem8(RDX, R15, Pk.FOG);
                // XMM12 = (0, 0, U, V): UV is no register of the list, so it holds for the run.
                x.PxorXmm(12, 12);
                x.Mov32(RAX, R15, Pk.UV);
                x.MovReg32Reg32(RCX, RAX); x.And32Imm(RCX, 0x3FFF); x.Pinsrd(12, RCX, 2);
                x.Shr32Imm(RAX, 16); x.And32Imm(RAX, 0x3FFF); x.Pinsrd(12, RAX, 3);
                for (int k = 0; k < 3; k++) x.MovdquLoad((byte)(6 + k), RBP, Pk.PsHead + 16 * k);
                for (int k = 0; k < 3; k++) x.MovdquLoad((byte)(9 + k), RBP, Pk.PsTail + 16 * k);
                x.Mov32(R13, RBX, Pk.PendCount);
                x.MovReg32Reg32(RAX, R13);
                x.Imul32RegRegImm32(RAX, RAX, Pk.PrimSize);
                x.Mov64(R12, RBX, Pk.Items);
                x.Add64RegReg(R12, RAX);                                  // the next batch slot
                x.Mov32(R14, RBP, Pk.PsStripParity);
                x.Add64Imm(RDI, -iter);                                   // one iteration short of the end
                int enter = x.JmpRel32Placeholder();

                byte[][] S = { new byte[] { 6, 7, 8 }, new byte[] { 9, 10, 11 }, new byte[] { 3, 4, 5 } };
                var topAt = new int[2, 3];                                // [variant N=0 / R=1, copy]
                var toTop = new List<(int Jump, int Variant, int Copy)>();
                var commonExit = new List<int>();
                void ToTop(int jump, int v, int c) => toTop.Add((jump, v, c));

                for (int c = 0; c < 3; c++)
                {
                    byte[] H = S[c], T = S[(c + 1) % 3], N = S[(c + 2) % 3];
                    int next = (c + 1) % 3;
                    var toBody = new List<int>();
                    var exitAt = new List<int>[2] { new List<int>(), new List<int>() };
                    int oddQ = 0, oddQDone = 0, special = 0, specialRestart = 0;
                    for (int v = 0; v < 2; v++)
                    {
                        topAt[v, c] = x.Position;
                        // Room for a whole iteration in the run.
                        x.Cmp64RegReg(RSI, RDI);
                        exitAt[v].Add(x.JaRel32Placeholder());
                        // A vertex that draws needs a batch slot (ADC set draws nothing).
                        x.PrefetchT0(RSI, ReadAheadBytes);
                        x.Mov64(R9, RSI, iter - 8);
                        BtR9(47);
                        toBody.Add(x.JbRel32Placeholder());
                        x.Cmp32(R13, RBX, Pk.PendCapacity);
                        exitAt[v].Add(x.JaeRel32Placeholder());
                        if (v == 0)
                            toBody.Add(x.JmpRel32Placeholder());
                    }
                    foreach (int j in toBody) x.PatchRel32(j, x.Position);

                    if (late)
                    {
                        // Q clamped (0 -> FLT_MIN, |NaN| -> FLT_MAX) aside: 2Q - 1 is above
                        // 0xFEFFFFFF for those two and for -0, which stays.
                        x.MovdquLoad(2, RSI, 0);                  // S T Q
                        x.Mov32(RAX, RSI, 8);
                        x.Lea32BaseIndexDisp(RCX, RAX, RAX, -1);
                        x.Cmp32Imm(RCX, unchecked((int)0xFEFFFFFFu));
                        oddQ = x.JaRel32Placeholder();
                        oddQDone = x.Position;
                        x.MovdquLoad(1, RSI, 16);
                        x.Pshufb(1, 14);                          // the colour
                        x.MovqLoad(0, RSI, 32);
                        x.Add64Imm(RSI, iter);
                        x.PandXmm(0, 13);
                        x.Psubd(0, 15);
                        x.MovdquReg(N[0], 0);
                        x.PsradImm(N[0], 4);
                        x.Punpcklqdq(N[0], 0);
                        x.Test32Imm(R10, 2);
                        int ownZ = x.JzRel32Placeholder();
                        x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 4); x.And32Imm(RAX, 0xFFFFFF);
                        x.MovReg64Reg64(RDX, R9); x.Shr64Imm(RDX, 36); x.And32Imm(RDX, 0xFF);
                        x.MovdXmmFromReg32(N[1], RAX);
                        int zKnown = x.JmpRel32Placeholder();
                        x.PatchRel32(ownZ, x.Position);
                        x.MovdXmmFromReg32(N[1], R9);
                        x.PatchRel32(zKnown, x.Position);
                        x.Punpckldq(N[1], 1);                     // Z colour
                        x.MovdXmmFromReg32(0, RDX);
                        x.Punpckldq(0, 2);                        // fog S
                        x.Punpcklqdq(N[1], 0);
                        x.MovdquReg(N[2], 2);
                        x.Shufps(N[2], 12, 0xE9);                 // T Q U V
                    }
                    else
                    {
                        // ST and RGBAQ, as EmitLeanStrip (EDX = the Q RGBAQ takes, R11D its colour,
                        // XMM2 = (S, T)).
                        if (kRgbaq == 0)
                            x.Mov32(RDX, R15, Pk.PackedQBits);
                        x.Mov64(R8, RSI, 16 * kSt);
                        x.MovMem64(R15, Pk.ST, R8);
                        x.MovqLoad(2, RSI, 16 * kSt);
                        x.Mov32(RAX, RSI, 16 * kSt + 8);
                        x.MovReg32Reg32(RCX, RAX);
                        x.And32Imm(RCX, 0x7FFFFFFF);
                        x.MovReg32Imm32(R9, 0x7F7FFFFF);
                        x.Cmp32Imm(RCX, 0x7F800000);
                        x.Cmova32RegReg(RAX, R9);
                        x.MovReg32Imm32(R9, 0x00800000);
                        x.Test64RegReg(RAX, RAX);
                        x.Cmove32RegReg(RAX, R9);
                        x.MovMem32(R15, Pk.PackedQBits, RAX);
                        if (kRgbaq == 1)
                            x.MovReg32Reg32(RDX, RAX);
                        x.MovdquLoad(0, RSI, 16 * kRgbaq);
                        x.Pshufb(0, 14);
                        x.MovdReg32FromXmm(R11, 0);
                        x.MovReg32Reg32(RAX, R11);
                        x.MovReg32Reg32(RCX, RDX);
                        x.Shl64Imm(RCX, 32);
                        x.Or64RegReg(RAX, RCX);
                        x.MovMem64(R15, Pk.RGBAQ, RAX);

                        // The vertex, into the new triple.
                        x.Add64Imm(RSI, iter);
                        x.Mov64(R9, RSI, -8);
                        x.MovqLoad(0, RSI, -16);
                        x.PandXmm(0, 13);
                        x.MovqLoad(1, RBX, Pk.Ofx);
                        x.Psubd(0, 1);
                        x.MovdquReg(N[0], 0);
                        x.PsradImm(N[0], 4);
                        x.Punpcklqdq(N[0], 0);
                        x.Test32Imm(R10, 2);
                        int plainZ = x.JzRel32Placeholder();
                        x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 4); x.And32Imm(RAX, 0xFFFFFF);
                        x.MovdXmmFromReg32(N[1], RAX);
                        x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                        x.MovMem64(R15, Pk.FOG, RAX);
                        int zDone = x.JmpRel32Placeholder();
                        x.PatchRel32(plainZ, x.Position);
                        x.MovdXmmFromReg32(N[1], R9);
                        x.PatchRel32(zDone, x.Position);
                        x.Pinsrd(N[1], R11, 1);
                        x.Mov32(RCX, R15, Pk.FOG); x.And32Imm(RCX, 0xFF);
                        x.Pinsrd(N[1], RCX, 2);
                        x.Insertps(N[1], 2, 0x30);                // lane 3 <- S
                        x.MovReg32Imm32(RAX, 0x3F800000);
                        x.Test64RegReg(RDX, RDX);
                        x.Cmove32RegReg(RDX, RAX);
                        x.Pshufd(N[2], 2, 0x01);                  // lane 0 <- T
                        x.Pinsrd(N[2], RDX, 1);
                        x.Blendps(N[2], 12, 0x0C);                // lanes 2, 3 <- U, V
                    }

                    // ADC: the strip moves on without a triangle; the next drawn one restarts.
                    BtR9(47);
                    int draws = x.JaeRel32Placeholder();
                    x.Add32Imm(R14, 1);
                    x.MovMem8Imm8(RBP, Pk.PsRestart, 1);
                    ToTop(x.JmpRel32Placeholder(), 1, next);

                    // The triangle: First (A, B from the FIFO) at parity 0 or after a restart.
                    x.PatchRel32(draws, x.Position);
                    if (late)
                    {
                        x.Test32RegReg(R14, R14);
                        special = x.JzRel32Placeholder();
                        x.CmpMem8Imm8(RBP, Pk.PsRestart, 0);
                        specialRestart = x.JnzRel32Placeholder();
                        EmitSlot();
                        x.MovReg32Reg32(RCX, R14);
                        x.And32Imm(RCX, 1);
                        x.Shl32Imm(RCX, 8);
                        x.Or32Imm(RCX, 4);
                        x.Add32Imm(R14, 1);
                        x.MovMem32(RAX, Pk.PrimKind, RCX);        // Kind 4, Odd, First 0
                        ToTop(x.JmpRel32Placeholder(), 1, next);

                        x.PatchRel32(oddQ, x.Position);
                        x.MovReg32Imm32(RCX, 0x7F7FFFFF);
                        x.Test32RegReg(RAX, RAX);
                        int notZero = x.JnzRel32Placeholder();
                        x.MovReg32Imm32(RCX, 0x00800000);
                        x.PatchRel32(notZero, x.Position);
                        x.Cmp32Imm(RAX, unchecked((int)0x80000000u));
                        x.PatchRel32(x.JeRel32Placeholder(), oddQDone);
                        x.Pinsrd(2, RCX, 2);
                        x.PatchRel32(x.JmpRel32Placeholder(), oddQDone);

                        x.PatchRel32(special, x.Position);
                        x.PatchRel32(specialRestart, x.Position);
                    }
                    // The next batch slot, RAX, with the vertex in it.
                    void EmitSlot()
                    {
                        x.MovReg64Reg64(RAX, R12);
                        x.Add64Imm(R12, Pk.PrimSize);
                        x.Add32Imm(R13, 1);
                        x.PrefetchW(RAX, 8 * Pk.PrimSize);
                        x.PrefetchW(RAX, 8 * Pk.PrimSize + 64);
                        x.PrefetchW(RAX, 8 * Pk.PrimSize + 128);
                        for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimC + 16 * k, N[k]);
                    }
                    x.MovReg32Reg32(RCX, R14);
                    x.MovReg32Reg32(R11, RCX);
                    x.And32Imm(RCX, 1);
                    x.Cmp32Imm(R11, 0);
                    x.SetccReg8(0x94, R11);                   // sete: parity == 0
                    x.Movzx32FromMem8(RAX, RBP, Pk.PsRestart);
                    x.Or32RegReg(R11, RAX);
                    x.Cmp32Imm(RAX, 0);
                    int noRestart = x.JzRel32Placeholder();
                    x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                    x.PatchRel32(noRestart, x.Position);
                    x.Movzx32FromReg8(R11, R11);
                    x.Add32Imm(R14, 1);
                    EmitSlot();
                    x.Shl32Imm(RCX, 8);
                    x.Or32Imm(RCX, 4);
                    x.MovMem32(RAX, Pk.PrimKind, RCX);        // Kind 4, Odd, First 0
                    x.Cmp32Imm(R11, 0);
                    int carried = x.JeRel32Placeholder();
                    for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimA + 16 * k, H[k]);
                    for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimB + 16 * k, T[k]);
                    x.MovMem8Imm8(RAX, Pk.PrimFirst, 1);
                    x.PatchRel32(carried, x.Position);
                    ToTop(x.JmpRel32Placeholder(), 1, next);

                    for (int v = 0; v < 2; v++)
                    {
                        // ---- this copy's exit: the FIFO and V from where they are ----
                        foreach (int j in exitAt[v]) x.PatchRel32(j, x.Position);
                        for (int k = 0; k < 3; k++) x.MovdquStore(RBP, Pk.PsHead + 16 * k, H[k]);
                        for (int k = 0; k < 3; k++) x.MovdquStore(RBP, Pk.PsTail + 16 * k, T[k]);
                        byte[] last = v == 0 ? N : T;
                        for (int k = 0; k < 3; k++) x.MovdquStore(RBX, V + 16 * k, last[k]);
                        if (late && v == 1)
                        {
                            x.Mov64(R8, RSI, -iter);
                            x.MovMem64(R15, Pk.ST, R8);
                            x.MovdquReg(0, last[2]);
                            x.Shufps(0, 0, 0x55);
                            x.MovdStore(R15, Pk.PackedQBits, 0);
                            x.MovdquReg(1, last[1]);
                            x.Shufps(1, 1, 0x55);
                            x.Punpckldq(1, 0);
                            x.MovqStore(R15, Pk.RGBAQ, 1);
                            x.Test32Imm(R10, 2);
                            int noFog = x.JzRel32Placeholder();
                            x.MovMem64(R15, Pk.FOG, RDX);
                            x.PatchRel32(noFog, x.Position);
                        }
                        commonExit.Add(x.JmpRel32Placeholder());
                    }
                }
                x.PatchRel32(enter, topAt[0, 0]);
                foreach (var (jump, v, c) in toTop) x.PatchRel32(jump, topAt[v, c]);

                // Write back: the run's end, Drew, the batch count, the strip parity; then the
                // saved registers.
                foreach (int e in commonExit) x.PatchRel32(e, x.Position);
                x.Add64Imm(RDI, iter);
                x.Cmp32(R13, RBX, Pk.PendCount);
                int noneDrawn = x.JeRel32Placeholder();
                SetDrew();
                x.PatchRel32(noneDrawn, x.Position);
                x.MovMem32(RBX, Pk.PendCount, R13);
                x.MovMem32(RBP, Pk.PsStripParity, R14);
                x.Mov64(R14, X64Reg.RSP, 160);
                for (int k = 0; k < 6; k++) x.MovdquLoad((byte)(6 + k), X64Reg.RSP, 16 * k);
                x.MovdquLoad(12, X64Reg.RSP, 112);
                x.MovdquLoad(13, X64Reg.RSP, 128);
                x.MovdquLoad(14, X64Reg.RSP, 144);
                x.MovdquLoad(15, X64Reg.RSP, 176);
                x.Mov64(R12, X64Reg.RSP, 96);
                x.Mov64(R13, X64Reg.RSP, 104);
                x.AddRspImm32(192);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
            }

            // ---- the lean strip loop for one register list ----
            // Entered from the steady iteration's tests with a triangle strip, its FIFO at two
            // vertices and the batch prepared -- what every following iteration of the run keeps
            // (same list, type and FIFO type; nothing here prepares or changes context). Each
            // iteration does what the steady iteration does for a strip, field for field, with the
            // FIFO's head and tail in XMM6-8 / XMM9-11, the batch slot count in R13D and the batch
            // in R12, written back (with run->V) when the run's room, the batch or the strip ends;
            // the steady tests then take over at `top`. XMM6-11 and R12-R13 are the caller's.
            void EmitLeanStrip(int count, int combo, int top)
            {
                // The common list ST, RGBAQ (either order) + the vertex: kept in registers from
                // the qwords to the vertex vectors, no reload of the GS registers just stored.
                int code0 = combo % 5, code1 = (combo / 5) % 5;
                bool stRgbaq = count == 2 && ((code0 == 1 && code1 == 2) || (code0 == 2 && code1 == 1));
                int kSt = code0 == 2 ? 0 : 1, kRgbaq = 1 - kSt;
                if (stRgbaq)
                {
                    EmitLeanStripRot(count, combo, top);
                    return;
                }
                // The iteration's qwords: the list is these registers and the vertex (RegCount,
                // R14D, is count + 1 for every list with a lean body). R14 holds the strip parity
                // through the loop instead, PsStripParity again on the way out.
                int stride = count + 1;
                // Kind, Odd, First and the pad after them: one dword store.
                if (Pk.PrimOdd != Pk.PrimKind + 1 || Pk.PrimFirst != Pk.PrimKind + 2 ||
                    (Pk.PrimC < Pk.PrimKind + 4 && Pk.PrimC + 48 > Pk.PrimKind) ||
                    (Pk.PrimA < Pk.PrimKind + 4 && Pk.PrimA + 48 > Pk.PrimKind) ||
                    (Pk.PrimB < Pk.PrimKind + 4 && Pk.PrimB + 48 > Pk.PrimKind))
                    throw new System.InvalidOperationException("VkPendingPrim: Kind/Odd/First are not one free dword");
                x.SubRspImm32(176);
                x.MovMem64(X64Reg.RSP, 160, R14);
                for (int k = 0; k < 6; k++) x.MovdquStore(X64Reg.RSP, 16 * k, (byte)(6 + k));
                x.MovMem64(X64Reg.RSP, 96, R12);
                x.MovMem64(X64Reg.RSP, 104, R13);
                // XMM13 = the XY mask, XMM14 = the RGBAQ gather: loaded once for the run instead
                // of an address and a memory operand per vertex.
                x.MovdquStore(X64Reg.RSP, 128, 13);
                x.MovdquStore(X64Reg.RSP, 144, 14);
                x.MovReg64Imm64(RCX, (long)XyMask);
                x.MovdquLoad(13, RCX, 0);
                x.MovReg64Imm64(RCX, (long)RgbaqGather);
                x.MovdquLoad(14, RCX, 0);
                if (stRgbaq)
                {
                    // XMM12 = (0, 0, U, V): UV is no register of the list, so it holds for the run.
                    x.MovdquStore(X64Reg.RSP, 112, 12);
                    x.PxorXmm(12, 12);
                    x.Mov32(RAX, R15, Pk.UV);
                    x.MovReg32Reg32(RCX, RAX); x.And32Imm(RCX, 0x3FFF); x.Pinsrd(12, RCX, 2);
                    x.Shr32Imm(RAX, 16); x.And32Imm(RAX, 0x3FFF); x.Pinsrd(12, RAX, 3);
                }
                for (int k = 0; k < 3; k++) x.MovdquLoad((byte)(6 + k), RBP, Pk.PsHead + 16 * k);
                for (int k = 0; k < 3; k++) x.MovdquLoad((byte)(9 + k), RBP, Pk.PsTail + 16 * k);
                x.Mov64(R12, RBX, Pk.Items);
                x.Mov32(R13, RBX, Pk.PendCount);
                x.Mov32(R14, RBP, Pk.PsStripParity);

                var exits = new List<int>();
                int loopTop = x.Position;
                // Room for a whole iteration in the run.
                x.MovReg64Reg64(RCX, RDI);
                x.Sub64RegReg(RCX, RSI);
                x.Shr64Imm(RCX, 4);
                x.Cmp32Imm(RCX, stride); exits.Add(x.JbRel32Placeholder());
                // A vertex that draws needs a batch slot (ADC set draws nothing).
                x.Lea64(RCX, RSI, stride * 16);
                x.Mov64(RDX, RCX, -8);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                int adcRoom = x.JnzRel32Placeholder();
                x.Cmp32(R13, RBX, Pk.PendCapacity); exits.Add(x.JaeRel32Placeholder());
                x.PatchRel32(adcRoom, x.Position);

                if (stRgbaq)
                {
                    // ST: S T to the register, Q clamped (0 -> FLT_MIN, |NaN| -> FLT_MAX) the
                    // same as EmitPackedSt, without branches. RGBAQ: the gathered colour with
                    // the Q it takes -- the old one when it comes first. EDX = that Q, R11D the
                    // colour, XMM2 = (S, T) for the vertex.
                    if (kRgbaq == 0)
                        x.Mov32(RDX, R15, Pk.PackedQBits);
                    x.Mov64(R8, RSI, 16 * kSt);
                    x.MovMem64(R15, Pk.ST, R8);
                    x.MovqLoad(2, RSI, 16 * kSt);
                    x.Mov32(RAX, RSI, 16 * kSt + 8);
                    x.MovReg32Reg32(RCX, RAX);
                    x.And32Imm(RCX, 0x7FFFFFFF);
                    x.MovReg32Imm32(R9, 0x7F7FFFFF);
                    x.Cmp32Imm(RCX, 0x7F800000);
                    x.Cmova32RegReg(RAX, R9);
                    x.MovReg32Imm32(R9, 0x00800000);
                    x.Test64RegReg(RAX, RAX);
                    x.Cmove32RegReg(RAX, R9);
                    x.MovMem32(R15, Pk.PackedQBits, RAX);
                    if (kRgbaq == 1)
                        x.MovReg32Reg32(RDX, RAX);
                    x.MovdquLoad(0, RSI, 16 * kRgbaq);
                    x.Pshufb(0, 14);
                    x.MovdReg32FromXmm(R11, 0);
                    x.MovReg32Reg32(RAX, R11);
                    x.MovReg32Reg32(RCX, RDX);
                    x.Shl64Imm(RCX, 32);
                    x.Or64RegReg(RAX, RCX);
                    x.MovMem64(R15, Pk.RGBAQ, RAX);
                }
                else
                    EmitSteadyBody(count, combo, gatherInXmm14: true);

                // The vertex qword: past it, RSI is the next iteration.
                x.Add64Imm(RSI, stride * 16);
                x.Mov64(R8, RSI, -16); x.Mov64(R9, RSI, -8);
                x.MovqLoad(0, RSI, -16);
                x.PandXmm(0, 13);
                x.MovqLoad(1, RBX, Pk.Ofx);
                x.Psubd(0, 1);
                x.MovdquReg(3, 0);
                x.PsradImm(3, 4);
                x.Punpcklqdq(3, 0);
                x.Test32Imm(R10, 2);
                int plainZ = x.JzRel32Placeholder();
                x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 4); x.And32Imm(RAX, 0xFFFFFF);
                x.MovdXmmFromReg32(4, RAX);
                x.MovReg64Reg64(RAX, R9); x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                x.MovMem64(R15, Pk.FOG, RAX);
                int zDone = x.JmpRel32Placeholder();
                x.PatchRel32(plainZ, x.Position);
                x.MovdXmmFromReg32(4, R9);
                x.PatchRel32(zDone, x.Position);
                if (stRgbaq)
                {
                    // XMM4 (Z Color Fog S), XMM5 (T Q U V) -- EmitVertexAttributes' lanes.
                    x.Pinsrd(4, R11, 1);
                    x.Mov32(RCX, R15, Pk.FOG); x.And32Imm(RCX, 0xFF);
                    x.Pinsrd(4, RCX, 2);
                    x.Insertps(4, 2, 0x30);                 // lane 3 <- S
                    x.MovReg32Imm32(RAX, 0x3F800000);
                    x.Test64RegReg(RDX, RDX);
                    x.Cmove32RegReg(RDX, RAX);
                    x.Pshufd(5, 2, 0x01);                   // lane 0 <- T
                    x.Pinsrd(5, RDX, 1);
                    x.Blendps(5, 12, 0x0C);                 // lanes 2, 3 <- U, V
                }
                else
                    EmitVertexAttributes(storeV: false);

                // ADC: the strip moves on without a triangle; the next drawn one restarts.
                x.MovReg64Reg64(RDX, R9);
                x.Shr64Imm(RDX, 47);
                x.Test32Imm(RDX, 1);
                int draws = x.JzRel32Placeholder();
                x.Add32Imm(R14, 1);
                for (int k = 0; k < 3; k++) x.MovdquReg((byte)(6 + k), (byte)(9 + k));
                for (int k = 0; k < 3; k++) x.MovdquReg((byte)(9 + k), (byte)(3 + k));
                x.MovMem8Imm8(RBP, Pk.PsRestart, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

                // The triangle: First (A, B from the FIFO) at parity 0 or after a restart.
                x.PatchRel32(draws, x.Position);
                x.MovReg32Reg32(RCX, R14);
                x.MovReg32Reg32(R11, RCX);
                x.And32Imm(RCX, 1);
                x.Cmp32Imm(R11, 0);
                x.SetccReg8(0x94, R11);                     // sete: parity == 0
                x.Movzx32FromMem8(RAX, RBP, Pk.PsRestart);
                x.Or32RegReg(R11, RAX);
                // A restart is spent by the first triangle after it (cleared only then).
                x.Cmp32Imm(RAX, 0);
                int noRestart = x.JzRel32Placeholder();
                x.MovMem8Imm8(RBP, Pk.PsRestart, 0);
                x.PatchRel32(noRestart, x.Position);
                x.Movzx32FromReg8(R11, R11);
                x.Add32Imm(R14, 1);
                x.MovReg32Reg32(RAX, R13);
                x.Imul32RegRegImm32(RAX, RAX, Pk.PrimSize);
                x.Add64RegReg(RAX, R12);
                x.Add32Imm(R13, 1);
                x.PrefetchW(RAX, 8 * Pk.PrimSize);
                x.PrefetchW(RAX, 8 * Pk.PrimSize + 64);
                x.PrefetchW(RAX, 8 * Pk.PrimSize + 128);
                for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimC + 16 * k, (byte)(3 + k));
                x.Shl32Imm(RCX, 8);
                x.Or32Imm(RCX, 4);
                x.MovMem32(RAX, Pk.PrimKind, RCX);          // Kind 4, Odd, First 0
                x.Cmp32Imm(R11, 0);
                int carried = x.JeRel32Placeholder();
                for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimA + 16 * k, (byte)(6 + k));
                for (int k = 0; k < 3; k++) x.MovdquStore(RAX, Pk.PrimB + 16 * k, (byte)(9 + k));
                x.MovMem8Imm8(RAX, Pk.PrimFirst, 1);
                x.PatchRel32(carried, x.Position);
                for (int k = 0; k < 3; k++) x.MovdquReg((byte)(6 + k), (byte)(9 + k));
                for (int k = 0; k < 3; k++) x.MovdquReg((byte)(9 + k), (byte)(3 + k));
                x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

                // Write back: the FIFO (count stays two), the batch count, the last vertex, the
                // strip parity; Drew when a triangle went into the batch.
                foreach (int e in exits) x.PatchRel32(e, x.Position);
                for (int k = 0; k < 3; k++) x.MovdquStore(RBP, Pk.PsHead + 16 * k, (byte)(6 + k));
                for (int k = 0; k < 3; k++) x.MovdquStore(RBP, Pk.PsTail + 16 * k, (byte)(9 + k));
                x.Cmp32(R13, RBX, Pk.PendCount);
                int noneDrawn = x.JeRel32Placeholder();
                SetDrew();
                x.PatchRel32(noneDrawn, x.Position);
                x.MovMem32(RBX, Pk.PendCount, R13);
                x.MovMem32(RBP, Pk.PsStripParity, R14);
                x.Mov64(R14, X64Reg.RSP, 160);
                for (int k = 0; k < 3; k++) x.MovdquStore(RBX, V + 16 * k, (byte)(3 + k));
                for (int k = 0; k < 6; k++) x.MovdquLoad((byte)(6 + k), X64Reg.RSP, 16 * k);
                if (stRgbaq)
                    x.MovdquLoad(12, X64Reg.RSP, 112);
                x.MovdquLoad(13, X64Reg.RSP, 128);
                x.MovdquLoad(14, X64Reg.RSP, 144);
                x.Mov64(R12, X64Reg.RSP, 96);
                x.Mov64(R13, X64Reg.RSP, 104);
                x.AddRspImm32(176);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
            }

            // ---- a CLUT load request the worker has not had (VkQueueClutLoadIfNeeded) ----
            // R8 TEX0, RCX the context (both kept). The pending primitives go first as their batch,
            // then the request; the elide key follows the request as EnqueueQueueClutLoad leaves it.
            // Anything this does not cover goes to `managed` before a write: deferred uploads, a
            // downloaded image to keep current, a host->local transfer still arriving, a parked
            // worker this would have to wake, an empty batch pool, a ring without room.
            void EmitNativeClutRequest(List<int> managed)
            {
                var toManaged = new List<int>();
                x.Push(RCX); x.Push(R8); x.Push(R12); x.Push(R13); x.Push(R14);
                // [RSP+24] TEX0.
                x.MovReg64Imm64(R11, (long)GsHandoff);
                x.Mov64(R10, R11, 0);                                  // RendererShared
                x.Test64RegReg(R10, R10); toManaged.Add(x.JzRel32Placeholder());
                x.Mov64(R14, R11, 3 * 8);                              // the front state
                x.Mov64(R12, R11, 1 * 8);                              // the ring words
                x.Mov64(R13, R11, 2 * 8);                              // the ring's slots
                x.CmpMem8Imm8(R10, Vulkan.VkHardwareRenderer.SharedDeferredOff, 0); toManaged.Add(x.JnzRel32Placeholder());
                x.CmpMem8Imm8(R10, Vulkan.VkHardwareRenderer.SharedDownloadOff, 0); toManaged.Add(x.JnzRel32Placeholder());
                x.Mov64(R9, R15, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TRXDIR)));
                x.Test32Imm(R9, 3);
                int notHostToLocal = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TRXREMAINING)), 0);
                toManaged.Add(x.JnzRel32Placeholder());
                x.PatchRel32(notHostToLocal, x.Position);
                // R9D = the jobs: the batch (pending primitives, a free batch to follow it) and the request.
                x.MovReg32Imm32(R9, 1);
                x.CmpMem32Imm8(RBX, Pk.PendCount, 0);
                int noBatch = x.JeRel32Placeholder();
                x.MovReg32Imm32(R9, 2);
                x.Mov32(RAX, R14, FrontBatchRent);
                x.Cmp32(RAX, R14, FrontBatchReturn); toManaged.Add(x.JeRel32Placeholder());
                x.PatchRel32(noBatch, x.Position);
                // A parked worker is not woken here: only while the jobs stay under its wake batch.
                x.CmpMem8Imm8(R10, Vulkan.VkHardwareRenderer.SharedParkedOff, 0);
                int awake = x.JeRel32Placeholder();
                x.Mov32(RAX, R10, Vulkan.VkHardwareRenderer.SharedSinceWakeOff);
                x.Add32RegReg(RAX, R9);
                x.Cmp32Imm(RAX, Vulkan.VkHardwareRenderer.GpuWakeBatchValue); toManaged.Add(x.JgeRel32Placeholder());
                x.PatchRel32(awake, x.Position);
                // The producer lock (GpuRing + 128).
                int lockTry = x.Position;
                x.Xor32RegReg(RAX, RAX);
                x.MovReg32Imm32(RDX, 1);
                x.Code.Add(0xF0); x.Code.Add(0x49); x.Code.Add(0x0F); x.Code.Add(0xB1); x.Code.Add(0x94); x.Code.Add(0x24); x.Code.AddI32(128); // lock cmpxchg [r12+128], rdx
                int locked = x.JeRel32Placeholder();
                x.Code.Add(0xF3); x.Code.Add(0x90);                                        // pause
                x.PatchRel32(x.JmpRel32Placeholder(), lockTry);
                x.PatchRel32(locked, x.Position);
                // Room for the jobs: tail - head + jobs <= slots.
                x.Mov64(RCX, R12, 0);                                  // tail
                x.MovReg64Reg64(RAX, RCX);
                x.Sub64(RAX, R12, 64);
                x.Add64RegReg(RAX, R9);
                x.Cmp64Imm(RAX, Vulkan.VkHardwareRenderer.GpuRingSlotCount);
                int room = x.JbeRel32Placeholder();
                x.MovMem64Imm32(R12, 128, 0);
                toManaged.Add(x.JmpRel32Placeholder());
                x.PatchRel32(room, x.Position);

                // RDX = the slot at tail RCX.
                void Slot()
                {
                    x.MovReg32Reg32(RDX, RCX);
                    x.And32Imm(RDX, Vulkan.VkHardwareRenderer.GpuRingSlotCount - 1);
                    x.Imul32RegRegImm32(RDX, RDX, Vulkan.VkHardwareRenderer.JobSize);
                    x.Add64RegReg(RDX, R13);
                }
                // VkFlushPendingPrims: the batch (index, count) and the next one off the free stack.
                x.CmpMem32Imm8(RBX, Pk.PendCount, 0);
                int noFlush = x.JeRel32Placeholder();
                Slot();
                x.MovMem8Imm8(RDX, Vulkan.VkHardwareRenderer.JobKindOff, (byte)Vulkan.VkHardwareRenderer.JobKindPrimitiveBatchValue);
                x.Mov32(RAX, R14, FrontBatchIndex);
                x.MovMem32(RDX, Vulkan.VkHardwareRenderer.JobU32AOff, RAX);
                x.Mov32(RAX, RBX, Pk.PendCount);
                x.MovMem32(RDX, Vulkan.VkHardwareRenderer.JobU32BOff, RAX);
                x.Add64Imm(RCX, 1);
                int pop = x.Position;
                x.Mov32(RAX, R14, FrontBatchFreeTop);
                x.Mov64(R11, R14, FrontBatchFreeRing);
                x.Mov32BaseIndexScale4Disp32(R11, R11, RAX, 0);         // next
                x.Code.Add(0xF0); x.Code.Add(0x45); x.Code.Add(0x0F); x.Code.Add(0xB1); x.Code.Add(0x9E); x.Code.AddI32(FrontBatchFreeTop); // lock cmpxchg [r14+top], r11d
                x.PatchRel32(x.JnzRel32Placeholder(), pop);
                x.AddMem32Imm32(R14, FrontBatchRent, 1);
                x.MovMem32(R14, FrontBatchIndex, RAX);
                x.Mov64(R11, R14, FrontBatchItems);
                x.Mov64BaseIndexScale8Disp32(R11, R11, RAX, 0);
                x.MovMem64(R14, FrontPendItems, R11);
                x.MovMem64(RBX, Pk.Items, R11);
                x.MovMem32Imm32(R14, FrontPendCount, 0);
                x.MovMem32Imm32(RBX, Pk.PendCount, 0);
                x.PatchRel32(noFlush, x.Position);
                // EnqueueQueueClutLoad(TEX0, TEXCLUT).
                Slot();
                x.MovMem8Imm8(RDX, Vulkan.VkHardwareRenderer.JobKindOff, (byte)Vulkan.VkHardwareRenderer.JobKindQueueClutLoadValue);
                x.Mov64(RAX, X64Reg.RSP, 24);
                x.MovMem64(RDX, Vulkan.VkHardwareRenderer.JobU64AOff, RAX);
                x.Mov64(RAX, R15, Off<GSState.VertexRegisters>(nameof(GSState.VertexRegisters.TEXCLUT)));
                x.MovMem64(RDX, Vulkan.VkHardwareRenderer.JobU64BOff, RAX);
                x.Add64Imm(RCX, 1);
                x.MovMem64(R12, 0, RCX);                               // publish the tail
                x.MovMem64Imm32(R12, 128, 0);                          // unlock
                x.CmpMem8Imm8(R10, Vulkan.VkHardwareRenderer.SharedParkedOff, 0);
                int notParked = x.JeRel32Placeholder();
                x.Add32MemReg(R10, Vulkan.VkHardwareRenderer.SharedSinceWakeOff, R9);
                x.PatchRel32(notParked, x.Position);

                // The elide key: none unless CSM1 with the draw spans known and none reaching the palette.
                x.Mov64(R11, RBX, Pk.ClutElide);
                x.MovMem64Imm32(R11, 0, 0);
                x.Mov64(R8, X64Reg.RSP, 24);
                var noKey = new List<int>();
                x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 55);
                x.Test32Imm(RAX, 1); noKey.Add(x.JnzRel32Placeholder());
                x.CmpMem8Imm8(R10, Vulkan.VkHardwareRenderer.SharedSpansKnownOff, 0); noKey.Add(x.JeRel32Placeholder());
                // first = CBP >> 5, pages = ((CBP + 3) >> 5) - (CBP >> 5) + 1.
                x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 37); x.And32Imm(RAX, 0x3FFF);
                x.MovReg32Reg32(R12, RAX); x.Shr32Imm(R12, 5);             // first
                x.MovReg32Reg32(R13, RAX); x.Add32Imm(R13, 3); x.Shr32Imm(R13, 5);
                x.Sub32RegReg(R13, R12); x.Add32Imm(R13, 1);               // pages
                x.MovMem32(R10, Vulkan.VkHardwareRenderer.SharedClutFirstOff, R12);
                x.MovMem32(R10, Vulkan.VkHardwareRenderer.SharedClutPagesOff, R13);
                EmitPageSpansIntersect(Vulkan.VkHardwareRenderer.SharedFrameFirstOff, Vulkan.VkHardwareRenderer.SharedFramePagesOff, noKey);
                EmitPageSpansIntersect(Vulkan.VkHardwareRenderer.SharedZFirstOff, Vulkan.VkHardwareRenderer.SharedZPagesOff, noKey);
                x.Mov64(R8, X64Reg.RSP, 24);                           // TEX0 (the span test used R8)
                x.MovReg64Imm64(RAX, unchecked((long)ClutRequestMask));
                x.And64RegReg(RAX, R8);
                x.MovMem64(R11, 0, RAX);
                foreach (int j in noKey) x.PatchRel32(j, x.Position);
                x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(R8); x.Pop(RCX);
                int done = x.JmpRel32Placeholder();
                foreach (int j in toManaged) x.PatchRel32(j, x.Position);
                x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(R8); x.Pop(RCX);
                managed.Add(x.JmpRel32Placeholder());
                x.PatchRel32(done, x.Position);
            }
            // VkHardwareRenderer.PageSpansIntersect(a = [R10+first], [R10+count], b = R12D, R13D):
            // jumps to `hit` when the spans share a page (of 512, wrapping). RAX RCX RDX clobbered.
            void EmitPageSpansIntersect(int aFirstOff, int aCountOff, List<int> hit)
            {
                var no = new List<int>();
                x.Mov32(RCX, R10, aFirstOff);
                x.Mov32(RDX, R10, aCountOff);
                x.Test32Imm(RDX, -1); no.Add(x.JzRel32Placeholder());
                x.Test32Imm(R13, -1); no.Add(x.JzRel32Placeholder());
                x.Cmp32Imm(RDX, 512); hit.Add(x.JaeRel32Placeholder());
                x.Cmp32Imm(R13, 512); hit.Add(x.JaeRel32Placeholder());
                x.And32Imm(RCX, 511);                                   // aFirst
                x.Push(R12);
                x.And32Imm(R12, 511);                                   // bFirst
                // Unwrapped both: aFirst < bEnd && bFirst < aEnd.
                x.MovReg32Reg32(RAX, RCX); x.Add32RegReg(RAX, RDX);     // aEnd
                x.Push(RAX);
                x.MovReg32Reg32(RAX, R12); x.Add32RegReg(RAX, R13);     // bEnd
                x.Cmp32Imm(RAX, 512);
                int wrapped = x.JaRel32Placeholder();
                x.Mov32(R8, X64Reg.RSP, 0);
                x.Cmp32Imm(R8, 512);
                int wrapped2 = x.JaRel32Placeholder();
                x.Cmp32RegReg(RCX, RAX);                                // aFirst < bEnd
                int notA = x.JaeRel32Placeholder();
                x.Cmp32RegReg(R12, R8);                                 // bFirst < aEnd
                int notB = x.JaeRel32Placeholder();
                x.AddRspImm32(8); x.Pop(R12);
                hit.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notA, x.Position);
                x.PatchRel32(notB, x.Position);
                x.AddRspImm32(8); x.Pop(R12);
                no.Add(x.JmpRel32Placeholder());
                // Wrapped: the split pieces. a0 = min(aCount, 512 - aFirst), a1 = aCount - a0; b likewise.
                x.PatchRel32(wrapped, x.Position);
                x.PatchRel32(wrapped2, x.Position);
                x.AddRspImm32(8);
                // R8D a0, RDX a1, RAX b0, R13 kept: b1 into [stack].
                x.MovReg32Imm32(R8, 512); x.Sub32RegReg(R8, RCX);
                x.Cmp32RegReg(R8, RDX);
                int a0Ok = x.JbeRel32Placeholder();
                x.MovReg32Reg32(R8, RDX);
                x.PatchRel32(a0Ok, x.Position);
                x.Sub32RegReg(RDX, R8);                                 // a1
                x.MovReg32Imm32(RAX, 512); x.Sub32RegReg(RAX, R12);
                x.Cmp32RegReg(RAX, R13);
                int b0Ok = x.JbeRel32Placeholder();
                x.MovReg32Reg32(RAX, R13);
                x.PatchRel32(b0Ok, x.Position);
                x.Push(R13);
                x.Sub32RegReg(R13, RAX);                                // b1
                var yes = new List<int>();
                var no2 = new List<int>();
                // aFirst < bFirst + b0 && bFirst < aFirst + a0.
                x.Push(RAX);
                x.Add32RegReg(RAX, R12);
                x.Cmp32RegReg(RCX, RAX);
                x.Pop(RAX);
                int t1 = x.JaeRel32Placeholder();
                x.Push(R8);
                x.Add32RegReg(R8, RCX);
                x.Cmp32RegReg(R12, R8);
                x.Pop(R8);
                yes.Add(x.JbRel32Placeholder());
                x.PatchRel32(t1, x.Position);
                // a1 != 0 && 0 < bFirst + b0 && bFirst < a1.
                x.Test32Imm(RDX, -1);
                int t2 = x.JzRel32Placeholder();
                x.Push(RAX);
                x.Add32RegReg(RAX, R12);
                x.Test32Imm(RAX, -1);
                x.Pop(RAX);
                int t2b = x.JzRel32Placeholder();
                x.Cmp32RegReg(R12, RDX);
                yes.Add(x.JbRel32Placeholder());
                x.PatchRel32(t2, x.Position);
                x.PatchRel32(t2b, x.Position);
                // b1 != 0 && aFirst < b1 && 0 < aFirst + a0.
                x.Test32Imm(R13, -1);
                int t3 = x.JzRel32Placeholder();
                x.Cmp32RegReg(RCX, R13);
                int t3b = x.JaeRel32Placeholder();
                x.Push(R8);
                x.Add32RegReg(R8, RCX);
                x.Test32Imm(R8, -1);
                x.Pop(R8);
                yes.Add(x.JnzRel32Placeholder());
                x.PatchRel32(t3, x.Position);
                x.PatchRel32(t3b, x.Position);
                // a1 != 0 && b1 != 0.
                x.Test32Imm(RDX, -1);
                no2.Add(x.JzRel32Placeholder());
                x.Test32Imm(R13, -1);
                no2.Add(x.JzRel32Placeholder());
                foreach (int j in yes) x.PatchRel32(j, x.Position);
                x.Pop(R13); x.Pop(R12);
                hit.Add(x.JmpRel32Placeholder());
                foreach (int j in no2) x.PatchRel32(j, x.Position);
                x.Pop(R13); x.Pop(R12);
                foreach (int j in no) x.PatchRel32(j, x.Position);
            }

            // PACKED RGBAQ, R8/R9 the qword: R, G, B, A are the low bytes of the four fields;
            // Q from the last ST.
            void EmitPackedRgbaq()
            {
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0xFF);
                x.MovReg64Reg64(RCX, R8); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 8); x.Or32RegReg(RAX, RCX);
                x.MovReg64Reg64(RCX, R9); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 16); x.Or32RegReg(RAX, RCX);
                x.MovReg64Reg64(RCX, R9); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0xFF); x.Shl32Imm(RCX, 24); x.Or32RegReg(RAX, RCX);
                x.Mov32(RCX, R15, Pk.PackedQBits);
                x.Shl64Imm(RCX, 32);
                x.Or64RegReg(RAX, RCX);
                x.MovMem64(R15, Pk.RGBAQ, RAX);
            }
            // PACKED UV, R8 the low half: U and V, 14 bits each.
            void EmitPackedUv()
            {
                x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0x3FFF);
                x.MovReg64Reg64(RCX, R8); x.Shr64Imm(RCX, 32); x.And32Imm(RCX, 0x3FFF); x.Shl32Imm(RCX, 16); x.Or32RegReg(RAX, RCX);
                x.MovMem64(R15, Pk.UV, RAX);
            }
            // PACKED ST, R8/R9 the qword: S T, and Q (0 -> FLT_MIN, NaN -> FLT_MAX) for RGBAQ.
            void EmitPackedSt()
            {
                x.MovMem64(R15, Pk.ST, R8);
                x.MovReg32Reg32(RAX, R9);
                x.Cmp32Imm(RAX, 0);
                int stNonZero = x.JnzRel32Placeholder();
                x.MovReg32Imm32(RAX, 0x00800000);
                int stStore1 = x.JmpRel32Placeholder();
                x.PatchRel32(stNonZero, x.Position);
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0x7FFFFFFF);
                x.Cmp32Imm(RCX, 0x7F800000);
                int stStore2 = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RAX, 0x7F7FFFFF);
                x.PatchRel32(stStore1, x.Position);
                x.PatchRel32(stStore2, x.Position);
                x.MovMem32(R15, Pk.PackedQBits, RAX);
            }

            // ---- exits: Q and the register index back into run, code in EAX ----
            var toSave = new List<int>();
            void Exit(List<int> sources, int code)
            {
                foreach (int s in sources) x.PatchRel32(s, x.Position);
                x.MovReg32Imm32(RAX, code);
                toSave.Add(x.JmpRel32Placeholder());
            }
            x.PatchRel32(toDone, x.Position);
            x.MovReg32Imm32(RAX, PackedExitDone);
            toSave.Add(x.JmpRel32Placeholder());
            Exit(exitRegister, PackedExitRegister);
            Exit(exitPrepare, PackedExitPrepare);
            Exit(exitFull, PackedExitBatchFull);
            Exit(exitMark, PackedExitMark);
            int saveExit = x.Position;
            foreach (int s in toSave) x.PatchRel32(s, saveExit);
            x.MovReg64Reg64(RCX, RSI);
            x.Sub64(RCX, RBX, Pk.Words);
            x.Shr64Imm(RCX, 4);
            x.MovMem32(RBX, Pk.Q, RCX);
            x.MovMem32(RBX, Pk.RegIndex, R13);
            if (!ad)
                x.AddRspImm32(8);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            foreach (int j in toAdvance) x.PatchRel32(j, advance);
            foreach (int j in toLoop) x.PatchRel32(j, loop);

            byte[] code = x.Code.ToArray();
            IntPtr entry = JITx86ExecutableMemory.AllocateRaw(code);
            {
                // Each register's handler: where its compare's jump was patched to (the first
                // compare of a register wins, as in the chain), the chain's fall-through otherwise.
                long* table = DispatchTables[mode];
                for (int r = 0; r < 128; r++)
                    table[r] = (long)entry + dispatchDefault;
                var seen = new bool[128];
                foreach (var (reg, patch) in dispatchCases)
                {
                    if ((uint)reg >= 128 || seen[reg]) continue;
                    seen[reg] = true;
                    int rel = BitConverter.ToInt32(code, patch);
                    table[reg] = (long)entry + patch + 4 + rel;
                }
            }
            // Section names for the sampling profiler.
            var labelNames = new System.Collections.Generic.List<string> { "entry", "loop", "advance" };
            var labelOffsets = new System.Collections.Generic.List<int> { 0, loop, advance };
            for (int b = 0; b < SteadyBodyCount; b++)
            {
                if (steadyBodies[b] != 0) { labelNames.Add($"steady {b}"); labelOffsets.Add(steadyBodies[b]); }
                if (leanBodies[b] != 0) { labelNames.Add($"lean {b}"); labelOffsets.Add(leanBodies[b]); }
            }
            JITx86ExecutableMemory.NameRegionLabels(entry, "GS front kernel " + mode, labelNames.ToArray(), labelOffsets.ToArray());
            if (steadyBodies[SteadyBodyCount - 1] != 0)
                for (int b = 0; b < SteadyBodyCount; b++)
                    SteadyBodyTable[b] = (long)entry + steadyBodies[b];
            if (leanBodies[SteadyBodyCount - 1] != 0)
                for (int b = 0; b < SteadyBodyCount; b++)
                    LeanStripTable[b] = (long)entry + leanBodies[b];
            return (delegate* unmanaged[SuppressGCTransition]<GsPackedRun*, int>)entry;
        }

        // StoreRegisterFront for one register, R8 = the value. Uses RAX, RCX, RDX, R9-R11.
        private static void EmitStoreRegister(X64Emitter x, uint r, int ctx)
        {
            bool target = false, textured = false, untextured = false;
            if (ctx >= 0)
            {
                x.Mov64(RCX, RBX, Pk.Ctx);
                if (ctx == 1)
                    x.Add64Imm(RCX, Pk.CtxSize);
            }
            int F(string name) => Pk.CtxField[name];
            switch (r)
            {
                case GIF_TEST_1: case GIF_TEST_2:
                    x.MovMem64(RCX, F("TEST"), R8); target = textured = untextured = true; break;
                case GIF_FBA_1: case GIF_FBA_2:
                    x.MovMem64(RCX, F("FBA"), R8); target = textured = untextured = true; break;
                case GIF_ALPHA_1: case GIF_ALPHA_2:
                    x.MovMem64(RCX, F("ALPHA"), R8); textured = untextured = true; break;
                case GIF_CLAMP_1: case GIF_CLAMP_2:
                    x.MovMem64(RCX, F("CLAMP"), R8); textured = true; break;
                case GIF_TEX1_1: case GIF_TEX1_2:
                    x.MovMem64(RCX, F("TEX1"), R8); textured = true; break;
                case GIF_MIPTBP1_1: case GIF_MIPTBP1_2:
                    x.MovMem64(RCX, F("MIPTBP1"), R8); textured = true; break;
                case GIF_MIPTBP2_1: case GIF_MIPTBP2_2:
                    x.MovMem64(RCX, F("MIPTBP2"), R8); textured = true; break;
                case GIF_ZBUF_1: case GIF_ZBUF_2:
                    x.MovMem64(RCX, F("ZBUF"), R8);
                    x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, 0x1FF); x.MovMem32(RCX, F("ZBP"), RAX);
                    x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 24);
                    x.And32Imm(RAX, 0x0F); x.Or32Imm(RAX, 0x30);
                    x.MovMem32(RCX, F("ZPSM"), RAX);
                    x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 32); x.And32Imm(RAX, 1);
                    x.MovMem8FromReg8(RCX, F("ZMSK"), RAX);
                    target = textured = untextured = true;
                    break;
                case GIF_SCISSOR_1: case GIF_SCISSOR_2:
                    x.MovMem64(RCX, F("SCISSOR"), R8);
                    x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, 0x7FF); x.MovMem32(RCX, F("SCAX0"), RAX);
                    x.MovReg32Reg32(RAX, R8); x.Shr32Imm(RAX, 16); x.And32Imm(RAX, 0x7FF); x.MovMem32(RCX, F("SCAX1"), RAX);
                    x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 32); x.And32Imm(RAX, 0x7FF); x.MovMem32(RCX, F("SCAY0"), RAX);
                    x.MovReg64Reg64(RAX, R8); x.Shr64Imm(RAX, 48); x.And32Imm(RAX, 0x7FF); x.MovMem32(RCX, F("SCAY1"), RAX);
                    target = textured = untextured = true;
                    break;
                case GIF_FRAME_1: case GIF_FRAME_2:
                    {
                        // R9D = FBW (max 32), R10D = PSM, R11D = FBMSK; the high indexed
                        // formats are CT32 lane masks.
                        x.MovReg32Reg32(R9, R8); x.Shr32Imm(R9, 16); x.And32Imm(R9, 0x3F);
                        x.Cmp32Imm(R9, 32);
                        int fbwOk = x.JbeRel32Placeholder();
                        x.MovReg32Imm32(R9, 32);
                        x.PatchRel32(fbwOk, x.Position);
                        x.MovReg32Reg32(R10, R8); x.Shr32Imm(R10, 24); x.And32Imm(R10, 0x3F);
                        x.MovReg64Reg64(R11, R8); x.Shr64Imm(R11, 32);
                        var lanes = new List<int>();
                        foreach ((uint psm, uint mask) in new[] { (GSPsm.PSMT8H, 0x00FFFFFFu), (GSPsm.PSMT4HH, 0x0FFFFFFFu), (GSPsm.PSMT4HL, 0xF0FFFFFFu) })
                        {
                            x.Cmp32Imm(R10, (int)psm);
                            int other = x.JnzRel32Placeholder();
                            x.MovReg32Imm32(R10, (int)GSPsm.PSMCT32);
                            x.MovReg32Imm32(R11, unchecked((int)mask));
                            lanes.Add(x.JmpRel32Placeholder());
                            x.PatchRel32(other, x.Position);
                        }
                        foreach (int j in lanes) x.PatchRel32(j, x.Position);
                        x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, 0x1FF); x.MovMem32(RCX, F("FBP"), RAX);
                        // FRAME = value with FBW, PSM, FBMSK replaced.
                        x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, unchecked((int)0xC0C0FFFFu));
                        x.MovReg32Reg32(RDX, R9); x.Shl32Imm(RDX, 16); x.Or64RegReg(RAX, RDX);
                        x.MovReg32Reg32(RDX, R10); x.Shl32Imm(RDX, 24); x.Or64RegReg(RAX, RDX);
                        x.MovReg32Reg32(RDX, R11); x.Shl64Imm(RDX, 32); x.Or64RegReg(RAX, RDX);
                        x.MovMem64(RCX, F("FRAME"), RAX);
                        x.Shl32Imm(R9, 6); x.MovMem32(RCX, F("FBW"), R9);
                        x.MovMem32(RCX, F("PSM"), R10);
                        x.MovMem32(RCX, F("FBMSK"), R11);
                        target = textured = untextured = true;
                        break;
                    }
                case GIF_XYOFFSET_1: case GIF_XYOFFSET_2:
                    {
                        x.MovMem64(RCX, F("XYOFFSET"), R8);
                        x.MovReg32Reg32(RAX, R8); x.And32Imm(RAX, 0xFFFF); x.MovMem32(RCX, Pk.CtxOfx, RAX);
                        x.MovReg64Reg64(RDX, R8); x.Shr64Imm(RDX, 32); x.And32Imm(RDX, 0xFFFF); x.MovMem32(RCX, Pk.CtxOfy, RDX);
                        // The context in use: the offsets the next vertices take.
                        x.Cmp64(RCX, RBX, Pk.CtxCur);
                        int other = x.JnzRel32Placeholder();
                        x.MovMem32(RBX, Pk.Ofx, RAX);
                        x.Mov64(RAX, R15, Pk.SMODE2); x.And32Imm(RAX, 3); x.Cmp32Imm(RAX, 3);
                        int fieldPhase = x.JnzRel32Placeholder();
                        x.And32Imm(RDX, ~0xF);
                        x.PatchRel32(fieldPhase, x.Position);
                        x.MovMem32(RBX, Pk.Ofy, RDX);
                        x.PatchRel32(other, x.Position);
                        break;
                    }
                default:
                    {
                        // TEXA, SCANMSK, DIMX, DTHE, COLCLAMP, PABE, FOGCOL: GS registers.
                        int offset = 0;
                        foreach (var h in HeldRegisters)
                            if (h.Reg == r) offset = h.RegOffset;
                        if (r == GIF_FOGCOL)
                        {
                            x.MovReg64Reg64(RAX, R8); x.And32Imm(RAX, 0xFFFFFF);
                            x.MovMem64(R15, offset, RAX);
                            textured = untextured = true;
                        }
                        else
                        {
                            x.MovMem64(R15, offset, R8);
                            if (r == GIF_TEXA) textured = true;
                            else target = textured = untextured = true;
                        }
                        break;
                    }
            }
            if (target || textured || untextured)
            {
                x.Mov64(RDX, RBX, Pk.Flags);
                if (target) x.MovMem8Imm8(RDX, Pk.FlagTarget, 1);
                if (textured) x.MovMem8Imm8(RDX, Pk.FlagTextured, 1);
                if (untextured) x.MovMem8Imm8(RDX, Pk.FlagUntextured, 1);
            }
        }
    }
}
