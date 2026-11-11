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
        private static readonly long* SteadyBodyTable =
            (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(SteadyBodyCount * 8));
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
            var toVertex = new int[4];
            x.Cmp32Imm(RAX, (int)GIF_XYZ2); toVertex[0] = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_XYZF2); toVertex[1] = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_RGBAQ); int toRgbaq = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_ST); int toSt = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_UV); int toUv = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_XYZ3); toVertex[2] = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_XYZF3); toVertex[3] = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_FOG); int toFog = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_PRIM); int toPrim = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_PACKED_NOP); toAdvance.Add(x.JeRel32Placeholder());
            if (ad)
            {
                x.Cmp32Imm(RAX, (int)GIF_AD_NOP); toAdvance.Add(x.JeRel32Placeholder());
            }
            var heldEntries = new int[HeldRegisters.Length];
            for (int i = 0; i < HeldRegisters.Length; i++)
            {
                x.Cmp32Imm(RAX, (int)HeldRegisters[i].Reg);
                heldEntries[i] = x.JeRel32Placeholder();
            }
            x.Cmp32Imm(RAX, (int)GIF_TEX0_1); int toTex01 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_TEX0_2); int toTex02 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_XYOFFSET_1); int toXyoffset1 = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, (int)GIF_XYOFFSET_2); int toXyoffset2 = x.JeRel32Placeholder();
            int toPrmodecont = -1, toPrmode = -1;
            var toTransfer = new (int Jump, int Offset)[3];
            if (ad)
            {
                x.Cmp32Imm(RAX, (int)GIF_PRMODECONT); toPrmodecont = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, (int)GIF_PRMODE); toPrmode = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, (int)GIF_BITBLTBUF); toTransfer[0] = (x.JeRel32Placeholder(), Pk.BITBLTBUF);
                x.Cmp32Imm(RAX, (int)GIF_TRXPOS); toTransfer[1] = (x.JeRel32Placeholder(), Pk.TRXPOS);
                x.Cmp32Imm(RAX, (int)GIF_TRXREG); toTransfer[2] = (x.JeRel32Placeholder(), Pk.TRXREG);
            }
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
                // TEX1.MTBA: SetTex0 derives MIPTBP1 -- managed.
                x.Mov64(RCX, RBX, Pk.Ctx);
                if (ctx == 1)
                    x.Add64Imm(RCX, Pk.CtxSize);
                x.Mov64(RAX, RCX, Pk.CtxField["TEX1"]);
                x.Test32Imm(RAX, 1 << 9);
                exitRegister.Add(x.JnzRel32Placeholder());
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
                exitRegister.Add(x.JnzRel32Placeholder());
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
            void EmitVertexAttributes()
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
                x.MovdquStore(RBX, V, 3); x.MovdquStore(RBX, V + 16, 4); x.MovdquStore(RBX, V + 32, 5);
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

                // The registers before the vertex, in list order.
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
                        int rest = combo;
                        for (int k = 0; k < count; k++)
                        {
                            int code = rest % 5; rest /= 5;
                            if (code == 1)
                            {
                                // RGBAQ: the four low bytes gathered, Q from the last ST.
                                x.MovdquLoad(0, RSI, 16 * k);
                                x.MovReg64Imm64(RCX, (long)RgbaqGather);
                                x.PshufbMem(0, RCX, 0);
                                x.MovdReg32FromXmm(RAX, 0);
                                x.Mov32(RCX, R15, Pk.PackedQBits);
                                x.Shl64Imm(RCX, 32);
                                x.Or64RegReg(RAX, RCX);
                                x.MovMem64(R15, Pk.RGBAQ, RAX);
                            }
                            else if (code == 2)
                            {
                                x.Mov64(R8, RSI, 16 * k); x.Mov64(R9, RSI, 16 * k + 8);
                                EmitPackedSt();
                            }
                            else if (code == 3)
                            {
                                x.Mov64(R8, RSI, 16 * k);
                                EmitPackedUv();
                            }
                            else if (code == 4)
                            {
                                x.Mov64(RAX, RSI, 16 * k + 8);
                                x.Shr64Imm(RAX, 36); x.And32Imm(RAX, 0xFF);
                                x.MovMem64(R15, Pk.FOG, RAX);
                            }
                        }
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
                x.PatchRel32(x.JmpRel32Placeholder(), top);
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
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(hold0, x.Position);
                StoreV(RBP, Pk.PsHead);
                x.MovMem32Imm32(RBP, Pk.PsCount, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                x.PatchRel32(hold1, x.Position);
                StoreV(RBP, Pk.PsTail);
                x.MovMem32Imm32(RBP, Pk.PsCount, 2);
                x.PatchRel32(x.JmpRel32Placeholder(), top);
                foreach (var d in declines) x.PatchRel32(d.Jump, x.Position);
                foreach (int k in generic) x.PatchRel32(k, x.Position);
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
            if (steadyBodies[SteadyBodyCount - 1] != 0)
                for (int b = 0; b < SteadyBodyCount; b++)
                    SteadyBodyTable[b] = (long)entry + steadyBodies[b];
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
