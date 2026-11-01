using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS
{
    // ============================================================================
    //  The PACKED front end: GIF PACKED qwords -> GS vertex registers -> vertex FIFO
    //  -> queued Vulkan primitives, in one loop over the payload.
    //
    //  Two payload forms: PACKED (the GIFtag register list, mode 0) and A+D runs
    //  (register in each qword, mode 1).
    //
    //  The kernel owns the vertex registers (RGBAQ, ST, UV, FOG, NOP, XYZ2, XYZF2,
    //  XYZ3, XYZF3), PRIM, and the draw-state registers whose setters only store and
    //  decode (TEST, ALPHA, CLAMP, TEX1, FBA, MIPTBP1/2, ZBUF, SCISSOR, FRAME, XYOFFSET,
    //  TEXA, SCANMSK, DIMX, DTHE, COLCLAMP, PABE, FOGCOL, A+D PRMODECONT/PRMODE; TEX0
    //  when it neither loads a CLUT nor derives MIPTBP1 from TEX1.MTBA) with the draw-cache
    //  dirty bits each sets
    //  (none for a rewrite of the value held); it steps the vertex FIFO for
    //  every primitive type -- PACKED with the indexed strip/fan carry, A+D as
    //  PrimitiveStream.Push and AcceptVertex do it -- writing finished primitives
    //  straight into the pending batch, and decides itself whether a primitive needs the
    //  target bound or the draw state applied (the managed prepare does nothing when no
    //  flag says otherwise). It stops, with nothing of the current qword applied, only for:
    //    1  any other register (TEX2/TEXCLUT/TEXFLUSH/transfers/...)     -- managed
    //    2  a primitive whose target/state really must be applied        -- managed
    //    3  a primitive to queue into a full batch                       -- managed
    //    4  an A+D primitive drawn into a frame base not yet recorded    -- managed
    //  and the managed side then re-enters at the same qword. Every job the GPU
    //  worker sees is produced in the same order as by the per-register path this
    //  replaces. tools/GsFrontDiff runs the emitted kernels beside RunPackedManaged on
    //  random state and payloads and compares every exit, primitive and byte written.
    //
    //  RunPackedManaged is the kernel's reference implementation; the emitted x64
    //  kernel (when published in PackedKernel) runs the same contract.
    // ============================================================================
    internal unsafe partial class PS2Vulkan
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct GsPackedRun
        {
            public ulong* Words;               // qword q at Words[2q], Words[2q + 1]
            public byte* Regs;                 // the GIFtag register list
            public GSState.VertexRegisters* Vr;
            public PrimitiveStream* Ps;
            public VkPendingPrim* Items;       // the pending batch
            public int Q;                      // next qword
            public int End;                    // qword count
            public int RegIndex;
            public int RegCount;
            public int Ofx;                    // current context offsets (12.4)
            public int Ofy;                    //   OFY field phase normalized
            public uint PrimType;
            public int UseUV;
            public int PendCount;
            public int PendCapacity;
            public int Prepared;               // primitives may be queued
            public int PrepareFailedQ;         // the qword whose prepare failed, or -1
            public int Drew;                   // a primitive was drawn: the frame is dirty
            public GSVertex V;                 // the emitted kernel's vertex under construction
            public int Mode;                   // 0 PACKED, 1 A+D
            public int FrameReady;             // VulkanBeginIfNeeded would return true at once
            public int ImagePending;           // an IMAGE transfer has unpublished rows
            public DrawCacheFlags* Flags;
            public ulong* Epoch;               // the renderer's render-target epoch
            public GSState.FrameContext* Ctx;  // Context[0], Context[1]
            public GSState.FrameContext* CtxCur; // the context PRIM selects
            public uint LastBase;              // lastPopulatedFrameBase
            public ulong* ClutElide;           // the renderer's ClutElideKeyPtr
        }

        internal const int PackedExitDone = 0;
        internal const int PackedExitRegister = 1;
        internal const int PackedExitPrepare = 2;
        internal const int PackedExitBatchFull = 3;
        internal const int PackedExitMark = 4;

        // The emitted kernel, when built; the reference otherwise.
        internal static delegate* unmanaged[SuppressGCTransition]<GsPackedRun*, int> PackedKernel;

        // PRIM, as WriteGifRegister / WriteGifAdRegisterNoTrace apply it: the attribute
        // source (PRMODECONT), the draw-cache dirty bits, the FIFO reset, and the context
        // the next vertices are offset by.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyPrimFront(GsPackedRun* run, ulong value)
        {
            GSState.VertexRegisters* vr = run->Vr;
            value &= 0x7FFUL;
            ulong before = (vr->PRIM & 7UL) | ((vr->PRMODECONT & 1UL) != 0 ? vr->PRIM & 0x7F8UL : vr->PRMODE & 0x7F8UL);
            if ((vr->PRMODECONT & 1UL) != 0)
                vr->PRIM = value;
            else
                vr->PRIM = (vr->PRIM & ~0x7UL) | (value & 0x7UL);
            ulong after = (vr->PRIM & 7UL) | ((vr->PRMODECONT & 1UL) != 0 ? vr->PRIM & 0x7F8UL : vr->PRMODE & 0x7F8UL);
            uint typeBefore = (uint)(before & 7UL), typeAfter = (uint)(after & 7UL);
            uint classBefore = typeBefore == 0 ? 0u : typeBefore <= 2 ? 1u : typeBefore <= 5 ? 2u : typeBefore == 6 ? 3u : 0u;
            uint classAfter = typeAfter == 0 ? 0u : typeAfter <= 2 ? 1u : typeAfter <= 5 ? 2u : typeAfter == 6 ? 3u : 0u;
            if (((before ^ after) & 0x7F8UL) != 0 || classBefore != classAfter)
            {
                run->Flags->TexturedConfigDirty = true;
                run->Flags->UntexturedConfigDirty = true;
            }
            if (((before ^ after) & 0x200UL) != 0)
                run->Flags->DrawTargetDirty = true;
            uint type = (uint)(vr->PRIM & 7UL);
            run->Ps->Reset(type);
            GSState.FrameContext* c = run->Ctx + (int)((after >> 9) & 1UL);
            run->CtxCur = c;
            run->Ofx = c->OFX;
            run->Ofy = (vr->SMODE2 & 0x3UL) == 0x3UL ? (int)(c->OFY & ~0xFu) : (int)c->OFY;
            run->PrimType = type;
            run->UseUV = (int)((after >> 8) & 1UL);
        }

        // PRMODECONT / PRMODE (A+D only: no PACKED descriptor names them), as
        // WriteGifAdRegisterNoTrace applies them: the register (PRMODE only while
        // PRMODECONT.AC is clear, then also PRIM's attribute bits), all three draw-cache
        // dirty bits, and the context and UV mode the new effective PRIM selects. The vertex
        // FIFO and the primitive type are untouched.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyPrimModeFront(GsPackedRun* run, uint r, ulong value)
        {
            GSState.VertexRegisters* vr = run->Vr;
            if (r == GIF_PRMODECONT)
            {
                vr->PRMODECONT = value;
            }
            else if ((vr->PRMODECONT & 1UL) == 0)
            {
                vr->PRMODE = value & 0x7F8UL;
                vr->PRIM = (vr->PRIM & 0x7UL) | (value & 0x7F8UL);
            }
            run->Flags->DrawTargetDirty = true;
            run->Flags->TexturedConfigDirty = true;
            run->Flags->UntexturedConfigDirty = true;
            ulong attributes = (vr->PRMODECONT & 1UL) != 0 ? vr->PRIM : vr->PRMODE;
            GSState.FrameContext* c = run->Ctx + (int)((attributes >> 9) & 1UL);
            run->CtxCur = c;
            run->Ofx = c->OFX;
            run->Ofy = (vr->SMODE2 & 0x3UL) == 0x3UL ? (int)(c->OFY & ~0xFu) : (int)c->OFY;
            run->UseUV = (int)((attributes >> 8) & 1UL);
        }

        // PreparePackedVulkanBatch would do nothing but return true: no IMAGE rows to
        // publish, the frame begun, the target bound and current, the textured state applied.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool PrepareIsNoOp(GsPackedRun* run)
        {
            DrawCacheFlags* f = run->Flags;
            return run->FrameReady != 0 && run->ImagePending == 0 && !f->DrawTargetDirty &&
                f->SeenRenderTargetEpoch == System.Threading.Volatile.Read(ref *run->Epoch) &&
                f->HasAppliedConfig && !f->LastConfigWasUntextured && !f->TexturedConfigDirty;
        }

        // A state register rewritten with the value it holds changes nothing (no setter
        // effect, no dirty bit): the held value, or null when the register is not one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong* HeldRegister(GsPackedRun* run, uint r)
        {
            GSState.FrameContext* c0 = run->Ctx, c1 = run->Ctx + 1;
            GSState.VertexRegisters* vr = run->Vr;
            return r switch
            {
                GIF_TEST_1 => &c0->TEST, GIF_TEST_2 => &c1->TEST,
                GIF_ALPHA_1 => &c0->ALPHA, GIF_ALPHA_2 => &c1->ALPHA,
                GIF_CLAMP_1 => &c0->CLAMP, GIF_CLAMP_2 => &c1->CLAMP,
                GIF_TEX1_1 => &c0->TEX1, GIF_TEX1_2 => &c1->TEX1,
                GIF_FBA_1 => &c0->FBA, GIF_FBA_2 => &c1->FBA,
                GIF_MIPTBP1_1 => &c0->MIPTBP1, GIF_MIPTBP1_2 => &c1->MIPTBP1,
                GIF_MIPTBP2_1 => &c0->MIPTBP2, GIF_MIPTBP2_2 => &c1->MIPTBP2,
                GIF_ZBUF_1 => &c0->ZBUF, GIF_ZBUF_2 => &c1->ZBUF,
                GIF_SCISSOR_1 => &c0->SCISSOR, GIF_SCISSOR_2 => &c1->SCISSOR,
                GIF_FRAME_1 => &c0->FRAME, GIF_FRAME_2 => &c1->FRAME,
                GIF_TEXA => &vr->TEXA, GIF_SCANMSK => &vr->SCANMSK, GIF_DIMX => &vr->DIMX,
                GIF_DTHE => &vr->DTHE, GIF_COLCLAMP => &vr->COLCLAMP, GIF_PABE => &vr->PABE,
                GIF_FOGCOL => &vr->FOGCOL,
                _ => null,
            };
        }

        // A draw-state register written with a new value: the GSState setter and the
        // draw-cache dirty bits MarkVulkanStateDirtyForRegister sets for it.
        private static void StoreRegisterFront(GsPackedRun* run, uint r, ulong value)
        {
            GSState.VertexRegisters* vr = run->Vr;
            DrawCacheFlags* f = run->Flags;
            GSState.FrameContext* c = run->Ctx + ((r == GIF_TEST_2 || r == GIF_ALPHA_2 || r == GIF_CLAMP_2 || r == GIF_TEX1_2 ||
                r == GIF_FBA_2 || r == GIF_MIPTBP1_2 || r == GIF_MIPTBP2_2 || r == GIF_ZBUF_2 || r == GIF_SCISSOR_2 ||
                r == GIF_FRAME_2 || r == GIF_XYOFFSET_2) ? 1 : 0);
            bool target = false, textured = false, untextured = false;
            switch (r)
            {
                case GIF_TEST_1: case GIF_TEST_2: c->TEST = value; target = textured = untextured = true; break;
                case GIF_FBA_1: case GIF_FBA_2: c->FBA = value; target = textured = untextured = true; break;
                case GIF_ALPHA_1: case GIF_ALPHA_2: c->ALPHA = value; textured = untextured = true; break;
                case GIF_CLAMP_1: case GIF_CLAMP_2: c->CLAMP = value; textured = true; break;
                case GIF_TEX1_1: case GIF_TEX1_2: c->TEX1 = value; textured = true; break;
                case GIF_MIPTBP1_1: case GIF_MIPTBP1_2: c->MIPTBP1 = value; textured = true; break;
                case GIF_MIPTBP2_1: case GIF_MIPTBP2_2: c->MIPTBP2 = value; textured = true; break;
                case GIF_ZBUF_1: case GIF_ZBUF_2:
                    c->ZBUF = value;
                    c->ZBP = (uint)(value & 0x1FFUL);
                    c->ZPSM = CoupleZbufPsmFront(c->PSM, (uint)((value >> 24) & 0x3FUL));
                    c->ZMSK = ((value >> 32) & 1UL) != 0;
                    target = textured = untextured = true;
                    break;
                case GIF_SCISSOR_1: case GIF_SCISSOR_2:
                    c->SCISSOR = value;
                    c->SCAX0 = (int)(value & 0x7FFUL);
                    c->SCAX1 = (int)((value >> 16) & 0x7FFUL);
                    c->SCAY0 = (int)((value >> 32) & 0x7FFUL);
                    c->SCAY1 = (int)((value >> 48) & 0x7FFUL);
                    target = textured = untextured = true;
                    break;
                case GIF_FRAME_1: case GIF_FRAME_2:
                    {
                        uint fbw = Math.Min((uint)((value >> 16) & 0x3FUL), 32u);
                        uint psm = (uint)((value >> 24) & 0x3FUL);
                        uint fbmsk = (uint)(value >> 32);
                        if (psm == GSPsm.PSMT8H) { psm = GSPsm.PSMCT32; fbmsk = 0x00FFFFFFu; }
                        else if (psm == GSPsm.PSMT4HH) { psm = GSPsm.PSMCT32; fbmsk = 0x0FFFFFFFu; }
                        else if (psm == GSPsm.PSMT4HL) { psm = GSPsm.PSMCT32; fbmsk = 0xF0FFFFFFu; }
                        c->FBP = (uint)(value & 0x1FFUL);
                        c->FRAME = (value & ~((0x3FUL << 16) | (0x3FUL << 24) | (0xFFFFFFFFUL << 32))) |
                            ((ulong)fbw << 16) | ((ulong)psm << 24) | ((ulong)fbmsk << 32);
                        c->FBW = fbw * 64u;
                        c->PSM = psm;
                        c->FBMSK = fbmsk;
                        c->ZPSM = CoupleZbufPsmFront(psm, c->ZPSM);
                        target = textured = untextured = true;
                        break;
                    }
                case GIF_XYOFFSET_1: case GIF_XYOFFSET_2:
                    c->XYOFFSET = value;
                    c->OFX = (int)(value & 0xFFFFUL);
                    c->OFY = (int)((value >> 32) & 0xFFFFUL);
                    if (c == run->CtxCur)
                    {
                        run->Ofx = c->OFX;
                        run->Ofy = (vr->SMODE2 & 0x3UL) == 0x3UL ? (int)(c->OFY & ~0xFu) : (int)c->OFY;
                    }
                    break;
                case GIF_TEXA: vr->TEXA = value; textured = true; break;
                case GIF_SCANMSK: vr->SCANMSK = value; target = textured = untextured = true; break;
                case GIF_DIMX: vr->DIMX = value; target = textured = untextured = true; break;
                case GIF_DTHE: vr->DTHE = value; target = textured = untextured = true; break;
                case GIF_COLCLAMP: vr->COLCLAMP = value; target = textured = untextured = true; break;
                case GIF_PABE: vr->PABE = value; target = textured = untextured = true; break;
                case GIF_FOGCOL: vr->FOGCOL = value & 0x00FFFFFFUL; textured = untextured = true; break;
            }
            if (target) f->DrawTargetDirty = true;
            if (textured) f->TexturedConfigDirty = true;
            if (untextured) f->UntexturedConfigDirty = true;
        }

        // TEX0, as WriteGifRegister applies it, when that is only GSState.SetTex0's decode
        // and store: false (nothing written) when TEX1.MTBA is on (SetTex0 derives
        // MIPTBP1) or the write queues a CLUT load the worker would act on
        // (VkQueueClutLoadIfNeeded) -- one identical to the request it last received, with
        // nothing written to the palette since and no IMAGE rows in flight, is a no-op
        // there (VkHardwareRenderer.ClutElideKeyPtr). A rewrite of the value held, decoded,
        // changes no draw state.
        internal static bool StoreTex0Front(GsPackedRun* run, int ctx, ulong value)
        {
            GSState.FrameContext* c = run->Ctx + ctx;
            if (((c->TEX1 >> 9) & 1UL) != 0)
                return false;
            if (VkTex0RequestsClutLoad(value))
            {
                if (run->ImagePending != 0 || run->ClutElide == null ||
                    *run->ClutElide != (value & ClutRequestMask))
                    return false;
            }
            bool decoded = c->Texture.TBP0 != 0 || c->Texture.TW != 0 || c->Texture.TH != 0;
            if (c->TEX0 == value && decoded)
                return true;
            c->Texture = GSState.DecodeTex0(value);
            c->TEX0 = value;
            run->Flags->TexturedConfigDirty = true;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint CoupleZbufPsmFront(uint framePsm, uint zbufPsm) =>
            (framePsm & 0x30u) == 0x30u ? (zbufPsm & ~0x30u) : (zbufPsm | 0x30u);

        // The kernel contract in C#: what the emitted kernel does, qword for qword.
        internal static int RunPackedManaged(GsPackedRun* run)
        {
            GSState.VertexRegisters* vr = run->Vr;
            PrimitiveStream* ps = run->Ps;
            bool ad = run->Mode != 0;
            while (run->Q < run->End)
            {
                ulong lo = run->Words[run->Q * 2];
                ulong hi = run->Words[run->Q * 2 + 1];
                uint r = ad ? (uint)(hi & 0x7FUL) : run->Regs[run->RegIndex];
                switch (r)
                {
                    case GIF_RGBAQ:
                        if (!ad)
                            vr->RGBAQ = ((ulong)vr->PackedQBits << 32) | (lo & 0xFFUL) | (((lo >> 32) & 0xFFUL) << 8) |
                                ((hi & 0xFFUL) << 16) | (((hi >> 32) & 0xFFUL) << 24);
                        else
                        {
                            uint q = (uint)(lo >> 32);
                            if (q == 0)
                                lo = (lo & 0xFFFFFFFFUL) | (0x3F800000UL << 32);
                            else if ((q & 0x7FFFFFFFu) > 0x7F800000u)
                                lo = (lo & 0xFFFFFFFFUL) | (0x7F7FFFFFUL << 32);
                            vr->RGBAQ = lo;
                        }
                        break;
                    case GIF_ST:
                        vr->ST = lo;
                        if (!ad)
                            vr->PackedQBits = SanitizePackedQ((uint)hi);
                        break;
                    case GIF_UV:
                        vr->UV = ad ? lo : (lo & 0x3FFFUL) | (((lo >> 32) & 0x3FFFUL) << 16);
                        break;
                    case GIF_FOG:
                        vr->FOG = ad ? (lo >> 56) & 0xFFUL : (hi >> 36) & 0xFFUL;
                        break;
                    case GIF_PACKED_NOP:
                        break;
                    case GIF_AD_NOP:
                        if (!ad)
                            return PackedExitRegister;
                        break;
                    case GIF_PRIM:
                        ApplyPrimFront(run, lo);
                        if (!ad)
                            run->Prepared = 0;
                        break;
                    case GIF_XYZ2:
                    case GIF_XYZF2:
                    case GIF_XYZ3:
                    case GIF_XYZF3:
                        {
                            if (ad)
                            {
                                int adExit = AdVertexManaged(run, r, lo);
                                if (adExit != PackedExitDone)
                                    return adExit;
                                break;
                            }
                            uint type = run->PrimType;
                            bool skip = r == GIF_XYZ3 || r == GIF_XYZF3;
                            bool emit = !skip && ((hi >> 47) & 1UL) == 0;
                            int count = ps->type != type ? 0 : ps->count;
                            bool completes = type == 0 ||
                                ((type == 1 || type == 2 || type == 6) && count >= 1) ||
                                ((type == 3 || type == 4 || type == 5) && count >= 2);
                            // Stop before touching anything: the managed side prepares or
                            // flushes and this qword runs again from the top.
                            if (emit && completes)
                            {
                                if (run->Prepared == 0 && run->PrepareFailedQ != run->Q)
                                {
                                    if (!PrepareIsNoOp(run))
                                        return PackedExitPrepare;
                                    run->Prepared = 1;
                                }
                                if (run->Prepared != 0 && run->PendCount == run->PendCapacity)
                                    return PackedExitBatchFull;
                            }

                            GSVertex v;
                            int fixedX = (int)(lo & 0xFFFFUL) - run->Ofx;
                            int fixedY = (int)((lo >> 32) & 0xFFFFUL) - run->Ofy;
                            v.X = fixedX >> 4;
                            v.Y = fixedY >> 4;
                            v.FixedX = fixedX;
                            v.FixedY = fixedY;
                            if (r == GIF_XYZ2 || r == GIF_XYZ3)
                            {
                                v.Z = (uint)hi;
                            }
                            else
                            {
                                v.Z = (uint)((hi >> 4) & 0xFFFFFFUL);
                                vr->FOG = (hi >> 36) & 0xFFUL;
                            }
                            v.Fog = (byte)vr->FOG;
                            ulong rgbaq = vr->RGBAQ;
                            v.Color = (uint)rgbaq;
                            ulong st = vr->ST;
                            v.S = BitConverter.UInt32BitsToSingle((uint)st);
                            v.T = BitConverter.UInt32BitsToSingle((uint)(st >> 32));
                            uint qBits = (uint)(rgbaq >> 32);
                            v.Q = qBits == 0 ? 1.0f : BitConverter.UInt32BitsToSingle(qBits);
                            ulong uv = vr->UV;
                            v.U = (int)(uv & 0x3FFFUL);
                            v.V = (int)((uv >> 16) & 0x3FFFUL);

                            bool canDraw = run->Prepared != 0;
                            if (ps->type != type)
                                ps->Reset(type);
                            switch (type)
                            {
                                case 0:
                                    ps->count = 0;
                                    if (emit && canDraw)
                                    {
                                        PackedQueue(run, 0, in v, in v, in v, false, false);
                                        run->Drew = 1;
                                    }
                                    break;
                                case 1:
                                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                    ps->count = 0;
                                    if (emit && canDraw)
                                    {
                                        PackedQueue(run, 1, in ps->head, in v, in v, false, false);
                                        run->Drew = 1;
                                    }
                                    break;
                                case 2:
                                    {
                                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                        bool drawn = emit && canDraw;
                                        if (drawn)
                                        {
                                            PackedQueue(run, 1, in ps->head, in v, in v, false, false);
                                            run->Drew = 1;
                                        }
                                        ps->head = v;
                                        ps->count = 1;
                                        break;
                                    }
                                case 3:
                                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                    if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                                    ps->count = 0;
                                    if (!emit)
                                    {
                                        // An ADC triangle counts as drawn; an XYZ3/XYZF3 one does not.
                                        if (!skip)
                                            run->Drew = 1;
                                        break;
                                    }
                                    if (!canDraw)
                                        break;
                                    PackedQueue(run, 2, in ps->head, in ps->tail, in v, false, false);
                                    run->Drew = 1;
                                    break;
                                case 4:
                                    {
                                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                        if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                                        bool odd = (ps->stripParity & 1u) != 0u;
                                        bool first = ps->stripParity == 0u || ps->restartHostIndexedCarry;
                                        ps->stripParity++;
                                        bool drawn = emit && canDraw;
                                        if (drawn)
                                        {
                                            if (first)
                                                PackedQueue(run, 4, in ps->head, in ps->tail, in v, odd, true);
                                            else
                                            {
                                                ref VkPendingPrim slot = ref run->Items[run->PendCount++];
                                                slot.Kind = 4;
                                                slot.C = v;
                                                slot.Odd = odd;
                                                slot.First = false;
                                            }
                                            run->Drew = 1;
                                        }
                                        ps->head = ps->tail;
                                        ps->tail = v;
                                        ps->count = 2;
                                        ps->restartHostIndexedCarry = !drawn;
                                        break;
                                    }
                                case 5:
                                    {
                                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                        if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                                        bool first = ps->fanPrimitiveCount == 0u || ps->restartHostIndexedCarry;
                                        ps->fanPrimitiveCount++;
                                        bool drawn = emit && canDraw;
                                        if (drawn)
                                        {
                                            if (first)
                                                PackedQueue(run, 5, in ps->head, in ps->tail, in v, false, true);
                                            else
                                            {
                                                ref VkPendingPrim slot = ref run->Items[run->PendCount++];
                                                slot.Kind = 5;
                                                slot.C = v;
                                                slot.First = false;
                                            }
                                            run->Drew = 1;
                                        }
                                        ps->tail = v;
                                        ps->count = 2;
                                        ps->restartHostIndexedCarry = !drawn;
                                        break;
                                    }
                                case 6:
                                    {
                                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                                        ps->count = 0;
                                        if (!emit || !canDraw)
                                            break;
                                        GSVertex spriteA = ps->head;
                                        if (run->UseUV == 0)
                                            spriteA.Q = v.Q;
                                        PackedQueue(run, 3, in spriteA, in v, in v, false, false);
                                        run->Drew = 1;
                                        break;
                                    }
                                default:
                                    ps->count = 0;
                                    break;
                            }
                            break;
                        }
                    case GIF_PRMODECONT:
                    case GIF_PRMODE:
                        if (!ad)
                            return PackedExitRegister;
                        ApplyPrimModeFront(run, r, lo);
                        break;
                    case GIF_TEX0_1:
                    case GIF_TEX0_2:
                        if (!StoreTex0Front(run, r == GIF_TEX0_2 ? 1 : 0, lo))
                            return PackedExitRegister;
                        if (!ad)
                            run->Prepared = 0;
                        break;
                    case GIF_BITBLTBUF:
                    case GIF_TRXPOS:
                    case GIF_TRXREG:
                        {
                            // As SetBitbltbuf/SetTrxpos/SetTrxreg: a new value with rows of a
                            // transfer still arriving publishes them first (managed side).
                            if (!ad)
                                return PackedExitRegister;
                            ulong* held = r == GIF_BITBLTBUF ? &vr->BITBLTBUF : r == GIF_TRXPOS ? &vr->TRXPOS : &vr->TRXREG;
                            if (*held != lo)
                            {
                                if (run->ImagePending != 0)
                                    return PackedExitRegister;
                                *held = lo;
                            }
                            break;
                        }
                    default:
                        {
                            ulong* held = HeldRegister(run, r);
                            if (held == null && r != GIF_XYOFFSET_1 && r != GIF_XYOFFSET_2)
                                return PackedExitRegister;
                            // A rewrite of the value held changes nothing (no dirty bit).
                            if (held == null || *held != (r == GIF_FOGCOL ? lo & 0x00FFFFFFUL : lo))
                                StoreRegisterFront(run, r, lo);
                            if (!ad && (r == GIF_CLAMP_1 || r == GIF_CLAMP_2))
                                run->Prepared = 0;
                            break;
                        }
                }
                run->Q++;
                if (!ad)
                    run->RegIndex = run->RegIndex + 1 == run->RegCount ? 0 : run->RegIndex + 1;
            }
            return PackedExitDone;
        }

        // An A+D XYZ2/XYZF2/XYZ3/XYZF3 write, as WriteGifAdRegisterNoTrace -> AcceptVertex
        // runs it: PrimitiveStream.Push (strips and fans queue plain triangles, the indexed
        // carry restarts), the prepare of VkSubmit* per primitive, and the frame marked
        // per drawn primitive. Returns an exit code, or PackedExitDone when applied.
        internal static int AdVertexManaged(GsPackedRun* run, uint r, ulong lo)
        {
            GSState.VertexRegisters* vr = run->Vr;
            PrimitiveStream* ps = run->Ps;
            uint type = run->PrimType;
            bool emit = r == GIF_XYZ2 || r == GIF_XYZF2;
            int count = ps->type != type ? 0 : ps->count;
            bool completes = type == 0 ||
                ((type == 1 || type == 2 || type == 6) && count >= 1) ||
                ((type == 3 || type == 4 || type == 5) && count >= 2);
            if (emit && completes)
            {
                GSState.FrameContext* fc = run->CtxCur;
                if (fc->FBW != 0 && GSVram.FrameBaseBytes(fc->FBP) != run->LastBase)
                    return PackedExitMark;
                if (run->Prepared == 0 && run->PrepareFailedQ != run->Q)
                {
                    if (!PrepareIsNoOp(run))
                        return PackedExitPrepare;
                    run->Prepared = 1;
                }
                if (run->Prepared != 0 && run->PendCount == run->PendCapacity)
                    return PackedExitBatchFull;
            }

            GSVertex v;
            int fixedX = (int)(lo & 0xFFFFUL) - run->Ofx;
            int fixedY = (int)((lo >> 16) & 0xFFFFUL) - run->Ofy;
            v.X = fixedX >> 4;
            v.Y = fixedY >> 4;
            v.FixedX = fixedX;
            v.FixedY = fixedY;
            if (r == GIF_XYZ2 || r == GIF_XYZ3)
            {
                v.Z = (uint)(lo >> 32);
            }
            else
            {
                v.Z = (uint)((lo >> 32) & 0xFFFFFFUL);
                vr->FOG = (lo >> 56) & 0xFFUL;
            }
            v.Fog = (byte)vr->FOG;
            ulong rgbaq = vr->RGBAQ;
            v.Color = (uint)rgbaq;
            ulong st = vr->ST;
            v.S = BitConverter.UInt32BitsToSingle((uint)st);
            v.T = BitConverter.UInt32BitsToSingle((uint)(st >> 32));
            uint qBits = (uint)(rgbaq >> 32);
            v.Q = qBits == 0 ? 1.0f : BitConverter.UInt32BitsToSingle(qBits);
            ulong uv = vr->UV;
            v.U = (int)(uv & 0x3FFFUL);
            v.V = (int)((uv >> 16) & 0x3FFFUL);

            bool canDraw = run->Prepared != 0;
            if (ps->type != type)
                ps->Reset(type);
            bool drawn = false;
            switch (type)
            {
                case 0:
                    ps->count = 0;
                    if (emit) { drawn = true; if (canDraw) PackedQueue(run, 0, in v, in v, in v, false, false); }
                    break;
                case 1:
                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                    ps->count = 0;
                    if (emit) { drawn = true; if (canDraw) PackedQueue(run, 1, in ps->head, in v, in v, false, false); }
                    break;
                case 2:
                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                    if (emit) { drawn = true; if (canDraw) PackedQueue(run, 1, in ps->head, in v, in v, false, false); }
                    ps->head = v;
                    ps->count = 1;
                    break;
                case 3:
                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                    if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                    ps->count = 0;
                    if (emit) { drawn = true; if (canDraw) PackedQueue(run, 2, in ps->head, in ps->tail, in v, false, false); }
                    break;
                case 4:
                    {
                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                        if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                        ps->next = v;
                        bool odd = (ps->stripParity & 1u) != 0u;
                        ps->stripParity++;
                        if (emit)
                        {
                            drawn = true;
                            if (canDraw)
                            {
                                if (odd) PackedQueue(run, 2, in ps->tail, in ps->head, in v, false, false);
                                else PackedQueue(run, 2, in ps->head, in ps->tail, in v, false, false);
                            }
                        }
                        ps->head = ps->tail;
                        ps->tail = v;
                        ps->count = 2;
                        ps->restartHostIndexedCarry = true;
                        break;
                    }
                case 5:
                    if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                    if (ps->count == 1) { ps->tail = v; ps->count = 2; break; }
                    ps->next = v;
                    ps->fanPrimitiveCount++;
                    if (emit) { drawn = true; if (canDraw) PackedQueue(run, 2, in ps->head, in ps->tail, in v, false, false); }
                    ps->tail = v;
                    ps->count = 2;
                    ps->restartHostIndexedCarry = true;
                    break;
                case 6:
                    {
                        if (ps->count == 0) { ps->head = v; ps->count = 1; break; }
                        ps->count = 0;
                        if (!emit)
                            break;
                        drawn = true;
                        if (!canDraw)
                            break;
                        GSVertex spriteA = ps->head;
                        if (run->UseUV == 0)
                            spriteA.Q = v.Q;
                        PackedQueue(run, 3, in spriteA, in v, in v, false, false);
                        break;
                    }
                default:
                    ps->count = 0;
                    break;
            }
            if (drawn)
            {
                run->Drew = 1;
                // Every A+D primitive is prepared on its own (VkSubmit*).
                run->Prepared = 0;
            }
            return PackedExitDone;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PackedQueue(GsPackedRun* run, byte kind, in GSVertex a, in GSVertex b, in GSVertex c, bool odd, bool first)
        {
            ref VkPendingPrim slot = ref run->Items[run->PendCount++];
            slot.Kind = kind;
            slot.A = a;
            slot.B = b;
            slot.C = c;
            slot.Odd = odd;
            slot.First = first;
        }
    }
}
