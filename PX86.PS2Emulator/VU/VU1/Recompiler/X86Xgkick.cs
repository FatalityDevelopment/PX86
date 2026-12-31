using PX86;
using System;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ====================================================================
        //  XGKICK: the credit-paced transfer, as emitted code
        // ====================================================================
        //  A streaming XGKICK pays one credit per executed cycle, so a qword comes
        //  due every second cycle for as long as the transfer runs. The chain used
        //  to leave the pair and call managed code for each of those, which made an
        //  active transfer cost a round trip every two cycles -- the VU ran native
        //  and its GIF hand-off did not.
        //
        //  The whole walk is emitted here instead: the credit gate, the GIF tag
        //  decode, the staging copy, the batch accumulation and every cursor update.
        //  Two things are left in managed code because they are not the VU:
        //
        //    arming   - one call per XGKICK instruction, not per qword;
        //    publish  - the GIF's own front end (CommitStat/DrainInline turns the
        //               ring into GS work), at most once per batch.
        //
        //  The pacing itself is the interpreter's: same credit cost, same 0xFFFF
        //  streaming bound, same wrap, and the same 32-qword publish batch -- that
        //  threshold is load-bearing and is not touched here.
        // ====================================================================

        // A qword's credit cost is a power of two, so the interpreter's divide and
        // multiply by it are shifts here. Derived from the constant itself rather
        // than written out, so the two cannot drift apart.

        // The GIF descriptors its PATH1 publish batches (GIFx86's BatchableRegMask: PRIM, RGBAQ, ST,
        // UV, XYZF2, XYZ2, FOG, XYZF3, XYZ3, NOP), one byte each: a packet whose descriptors are
        // all here (a single one not NOP) and PACKED is one the publish walks natively.
        private static readonly byte* MergeBatchable = InitMergeBatchable();
        private static byte* InitMergeBatchable()
        {
            byte* t = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);
            for (int d = 0; d < 16; d++) t[d] = (byte)((0xB43F >> d) & 1);
            return t;
        }

        private static readonly byte CreditShift =
            (byte)System.Numerics.BitOperations.TrailingZeroCount(VU1.XgkickCyclesPerQword);

        // A mark is R10 - offset + this: never 0, and SmartEventLimit + this - mark is its cycle.
        private const int XgkickMarkBias = 0x40000000;

        private static void EmitXgkickMark(X64Emitter x, int nowOffset)
        {
            x.Lea64(RAX, R10, XgkickMarkBias - nowOffset);
            x.MovMem64(Reg.State, St.XgkickMarkTime, RAX);
        }

        // The mark of cycle SmartXgBase.
        private static void EmitXgkickMarkAtBase(X64Emitter x)
        {
            x.Mov64(RAX, Reg.State, St.SmartEventLimit);
            x.Sub64(RAX, Reg.State, St.SmartXgBase);
            x.Add64Imm(RAX, XgkickMarkBias);
            x.MovMem64(Reg.State, St.XgkickMarkTime, RAX);
        }

        // RAX = the event limit about to be stored: a waiting mark keeps its cycle.
        private static void EmitXgkickMarkRebase(X64Emitter x)
        {
            x.Mov64(RCX, Reg.State, St.XgkickMarkTime);
            x.Test64RegReg(RCX, RCX);
            int none = x.JzRel32Placeholder();
            x.Add64RegReg(RCX, RAX);
            x.Sub64(RCX, Reg.State, St.SmartEventLimit);
            x.MovMem64(Reg.State, St.XgkickMarkTime, RCX);
            x.PatchRel32(none, x.Position);
        }

        private static bool IsXgkickCheckedStore(in VU1.VU_ICacheEntry p) =>
            !p.I_BIT && p.L_DEST != 0 && p.LowerIndex is
                L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
                L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR;

        // The addresses of the stores in pairs first..last, as a VI's value at first plus a
        // constant: at[k] = (register << 16) | (constant & 0xFFFF), in store order, up to the
        // first that cannot be written that way. Returns how many, lastStore the last one's pair.
        private static int XgkickStoreAddresses(VU1.VU_ICacheEntry[] d, int first, int last, Span<int> at, out int lastStore)
        {
            lastStore = first;
            Span<int> vi = stackalloc int[32];
            for (int r = 0; r < 32; r++) vi[r] = r << 16;
            int stores = 0;
            for (int i = first; i <= last; i++)
            {
                ref VU1.VU_ICacheEntry p = ref d[i];
                if (p.I_BIT || p.LowerIndex < 0) continue;
                int op = p.LowerIndex;
                bool vectorStore = op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI;
                int address = vectorStore ? p.L_IT : p.L_IS;
                if (IsXgkickCheckedStore(in p))
                {
                    if (vi[address] < 0) return stores;
                    lastStore = i;
                    int offset = op == L.ASM_LOWER_SQD ? -1
                        : op is L.ASM_LOWER_SQ or L.ASM_LOWER_ISW ? p.L_IMM11 : 0;
                    at[stores++] = Plus(vi[address], offset);
                }
                switch (op)
                {
                    case L.ASM_LOWER_LQD: case L.ASM_LOWER_SQD:
                        if (address != 0) vi[address] = Plus(vi[address], -1);
                        break;
                    case L.ASM_LOWER_LQI: case L.ASM_LOWER_SQI:
                        if (address != 0) vi[address] = Plus(vi[address], 1);
                        break;
                    case L.ASM_LOWER_IADDI:
                        if (p.L_IT != 0) vi[p.L_IT] = Plus(vi[p.L_IS], p.L_IMM5);
                        break;
                    case L.ASM_LOWER_IADDIU:
                        if (p.L_IT != 0) vi[p.L_IT] = Plus(vi[p.L_IS], p.L_IMM15);
                        break;
                    case L.ASM_LOWER_ISUBIU:
                        if (p.L_IT != 0) vi[p.L_IT] = Plus(vi[p.L_IS], -p.L_IMM15);
                        break;
                    case L.ASM_LOWER_IADD: case L.ASM_LOWER_IOR:
                        if (p.L_ID != 0)
                            vi[p.L_ID] = p.L_IT == 0 ? vi[p.L_IS] : p.L_IS == 0 ? vi[p.L_IT] : -1;
                        break;
                    case L.ASM_LOWER_ISUB: case L.ASM_LOWER_IAND:
                        if (p.L_ID != 0) vi[p.L_ID] = -1;
                        break;
                    case L.ASM_LOWER_ILW: case L.ASM_LOWER_ILWR: case L.ASM_LOWER_MTIR:
                    case L.ASM_LOWER_XTOP: case L.ASM_LOWER_XITOP:
                        if (p.L_IT != 0) vi[p.L_IT] = -1;
                        break;
                    case L.ASM_LOWER_FCAND: case L.ASM_LOWER_FCEQ: case L.ASM_LOWER_FCOR:
                        vi[1] = -1;
                        break;
                    case L.ASM_LOWER_FCGET:
                    case L.ASM_LOWER_FMAND: case L.ASM_LOWER_FMEQ: case L.ASM_LOWER_FMOR:
                    case L.ASM_LOWER_FSAND: case L.ASM_LOWER_FSEQ: case L.ASM_LOWER_FSOR:
                        if (p.L_IT != 0) vi[p.L_IT] = -1;
                        break;
                    case L.ASM_LOWER_FCSET: case L.ASM_LOWER_FSSET:
                    case L.ASM_LOWER_LQ: case L.ASM_LOWER_SQ: case L.ASM_LOWER_ISW: case L.ASM_LOWER_ISWR:
                    case L.ASM_LOWER_MOVE: case L.ASM_LOWER_MR32: case L.ASM_LOWER_MFIR: case L.ASM_LOWER_MFP:
                    case L.ASM_LOWER_B: case L.ASM_LOWER_JR:
                    case L.ASM_LOWER_IBEQ: case L.ASM_LOWER_IBNE: case L.ASM_LOWER_IBGEZ:
                    case L.ASM_LOWER_IBGTZ: case L.ASM_LOWER_IBLEZ: case L.ASM_LOWER_IBLTZ:
                        break;
                    default:
                        for (int r = 1; r < 32; r++) vi[r] = -1;
                        break;
                }
            }
            return stores;

            static int Plus(int value, int add) =>
                value < 0 ? -1 : (value & ~0xFFFF) | ((value + add) & 0xFFFF);
        }

        // The tests of a run of a block's stores ahead of the first: all outside what the transfer in
        // flight can still read, or one of the jumps added to inside is taken. lastOffset is
        // the last store's cycle, the one mark they leave.
        private static void EmitXgkickRunCheck(X64Emitter x, ReadOnlySpan<int> stores, int lastOffset, List<int> inside)
        {
            const int GroupSpan = 32;
            bool near = stores.Length <= 2;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int idle = near ? x.JccRel8Placeholder(0x84) : x.JzRel32Placeholder();
            uint done = 0;
            for (int k = 0; k < stores.Length; k++)
            {
                if ((done >> k & 1) != 0) continue;
                int low = (short)stores[k], high = low;
                for (int n = k; n < stores.Length; n++)
                {
                    if ((done >> n & 1) != 0 || stores[n] >> 16 != stores[k] >> 16) continue;
                    int c = (short)stores[n], lower = Math.Min(low, c), upper = Math.Max(high, c);
                    if (upper - lower >= GroupSpan) continue;
                    low = lower;
                    high = upper;
                    done |= 1u << n;
                }
                ReadVIPlus(x, RCX, stores[k] >> 16, low);
                x.Sub32(RCX, Reg.State, St.XgkickExtentStart);
                x.And32Imm(RCX, 0x3FF);
                x.Cmp32(RCX, Reg.State, St.XgkickExtentLen);
                inside.Add(x.JbRel32Placeholder());
                if (high != low)
                {
                    x.Cmp32Imm(RCX, 0x3FF - (high - low));
                    inside.Add(x.JaRel32Placeholder());
                }
            }
            EmitXgkickMark(x, lastOffset);
            if (near) x.PatchRel8(idle, x.Position);
            else x.PatchRel32(idle, x.Position);
        }

        private static void EmitXgkickBeforeStore(X64Emitter x, in VU1.VU_ICacheEntry p,
            bool smart, int nowOffset = 0)
        {
            if (_smartStoreChecked) return;
            if (p.I_BIT || p.L_DEST == 0 || p.LowerIndex is not
                (L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI or
                 L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR))
                return;

            bool byExtent = smart && _smartV2Emit && XgkickExtentEntry != 0;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int idle = byExtent ? x.JccRel8Placeholder(0x84) : x.JzRel32Placeholder();
            int op = p.LowerIndex;
            bool vectorStore = op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI;
            int addressReg = vectorStore ? p.L_IT : p.L_IS;
            int offset = op == L.ASM_LOWER_SQD ? -1
                : op is L.ASM_LOWER_SQ or L.ASM_LOWER_ISW ? p.L_IMM11 : 0;
            void StoreQword(X64Reg r)
            {
                ReadVIPlus(x, r, addressReg, offset);
            }
            void Now(X64Reg r)
            {
                x.Mov64(r, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(r, R10);
                if (nowOffset != 0) x.Add64Imm(r, nowOffset);
            }
            if (byExtent)
            {
                // A store outside where the transfer can still read (the extent) changes
                // nothing it takes: it only marks the cycle the per-store drain would have run
                // at (XgkickMarkTime, replayed at the next event, XGKICK or exit). A store inside
                // it -- or with the extent not walked -- takes the full test below.
                StoreQword(RCX);
                x.Sub32(RCX, Reg.State, St.XgkickExtentStart);
                x.And32Imm(RCX, 0x3FF);
                x.Cmp32(RCX, Reg.State, St.XgkickExtentLen);
                int inside = x.JbRel32Placeholder();
                int markFast = x.Position;
                EmitXgkickMark(x, nowOffset);
                x.PatchRel8(idle, x.Position);
                int resume = x.Position;
                // The rest is out of line (EmitColdPaths): nearly every store stops above, and
                // it is several times the size of the store itself.
                x.AddColdPath(inside, _ =>
                {
                    x.CmpMem32Imm8(Reg.State, St.XgkickExtentLen, -1);
                    int walked = x.JnzRel32Placeholder();
                    x.SubRspImm32(8);
                    x.MovReg64Imm64(RAX, XgkickExtentEntry);
                    x.CallReg(RAX);
                    x.AddRspImm32(8);
                    StoreQword(RCX);
                    x.Sub32(RCX, Reg.State, St.XgkickExtentStart);
                    x.And32Imm(RCX, 0x3FF);
                    x.Cmp32(RCX, Reg.State, St.XgkickExtentLen);
                    x.PatchRel32(x.JaeRel32Placeholder(), markFast);
                    x.PatchRel32(walked, x.Position);
                    // Inside: this store may rewrite a tag the walk read.
                    x.MovMem32Imm32(Reg.State, St.XgkickExtentLen, -1);
                    Now(RCX);
                    x.MovReg64Reg64(RAX, RCX);
                    x.Sub64(RAX, Reg.State, St.SmartXgBase);
                    x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
                    x.MovMem64(Reg.State, St.SmartXgBase, RCX);
                    x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickCyclesPerQword);
                    int markOnly = x.JlRel32Placeholder();
                    x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                    int armingNow = x.JnzRel32Placeholder();
                    StoreQword(RCX);
                    x.Sub32(RCX, Reg.State, St.XgkickQwordAddress);
                    x.And32Imm(RCX, 0x3FF);
                    x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
                    x.Sar32Imm(RAX, CreditShift);
                    x.Cmp32RegReg(RCX, RAX);
                    int drainNowExt = x.JbRel32Placeholder();
                    x.PatchRel32(markOnly, x.Position);
                    EmitXgkickMarkAtBase(x);
                    x.PatchRel32(x.JmpRel32Placeholder(), resume);
                    x.PatchRel32(drainNowExt, x.Position);
                    x.PatchRel32(armingNow, x.Position);
                    x.SubRspImm32(8);
                    EmitCallRoutine(x, Routine.XgkickDrain);
                    x.AddRspImm32(8);
                    x.PatchRel32(x.JmpRel32Placeholder(), resume);
                });
                return;
            }
            if (smart)
            {
                // Include elapsed stalls, but not this store's issue cycle. Eligible
                // bytes must leave DMEM before the store can reuse the packet buffer.
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                x.MovReg64Reg64(RAX, RCX);
                x.Sub64(RAX, Reg.State, St.SmartXgBase);
                x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
                x.MovMem64(Reg.State, St.SmartXgBase, RCX);
            }
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickCyclesPerQword);
            int notDue = x.JlRel32Placeholder();
            int skip = -1;
            if (smart && _smartV2Emit)
            {
                // The drain only has to run before a store that lands in what it would copy
                // now: the credit-paid qwords from the cursor on, one contiguous run of data
                // memory (tags are qwords of it and cost credit like the rest). A store
                // anywhere else leaves those bytes as they are, so the transfer is the same
                // whenever the drain takes them -- the next store into them, the next XGKICK,
                // or the replay of this store's drain (XgkickMarkCredit) at the next event or
                // exit. A kick still being armed always drains.
                x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                int arming = x.JnzRel32Placeholder();
                StoreQword(RCX);
                x.Sub32(RCX, Reg.State, St.XgkickQwordAddress);
                x.And32Imm(RCX, 0x3FF);
                x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
                x.Sar32Imm(RAX, CreditShift);
                x.Cmp32RegReg(RCX, RAX);
                int drainNow = x.JbRel32Placeholder();
                EmitXgkickMarkAtBase(x);
                skip = x.JmpRel32Placeholder();
                x.PatchRel32(drainNow, x.Position);
                x.PatchRel32(arming, x.Position);
            }
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            // GIF backpressure leaves the untransferred bytes in DMEM. The store
            // still issues; this is not a second XGKICK's transfer-completion wait.
            x.PatchRel32(notDue, x.Position);
            if (skip >= 0) x.PatchRel32(skip, x.Position);
            x.PatchRel32(idle, x.Position);
        }

        // Result in EAX: 1 = VU1 carries on, 0 = the GIF would not take the qword
        // and the run ends, exactly as the managed drain's return value.
        // smartV2: the drain a store skipped (XgkickMarkCredit), run now with the credit it
        // would have had there; the credit paid since goes back on top. A drain is chunk
        // invariant -- one call with the sum of the credits is the calls one after another --
        // so the transfer stands exactly where the per-store drains would have left it. The
        // store's drain ran before any later XGKICK was recorded: a request pending since,
        // and the drain-due flag, are held out of it and put back.
        // The credit at the mark is the credit (as of SmartXgBase) plus the cycles from
        // SmartXgBase to the mark, which may be either side of it.
        private static void EmitXgkickMarkReplay(X64Emitter x)
        {
            x.Mov64(RAX, Reg.State, St.XgkickMarkTime);
            x.Test64RegReg(RAX, RAX);
            int none = x.JzRel32Placeholder();
            x.Neg64(RAX);
            x.Add64(RAX, Reg.State, St.SmartEventLimit);
            x.Add64Imm(RAX, XgkickMarkBias);
            x.Sub64(RAX, Reg.State, St.SmartXgBase);
            x.MovMem32(Reg.State, St.XgkickMarkRest, RAX);
            x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
            // Two pushes and eight more: the same 8 mod 16 the callers' own drain calls take.
            x.Mov32(RCX, Reg.State, St.XgkickRequestPending);
            x.Push(RCX);
            x.Mov32(RCX, Reg.State, St.XgkickDrainDue);
            x.Push(RCX);
            x.SubRspImm32(8);
            x.MovMem32Imm32(Reg.State, St.XgkickRequestPending, 0);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.Pop(RCX);
            x.MovMem32(Reg.State, St.XgkickDrainDue, RCX);
            x.Pop(RCX);
            x.MovMem32(Reg.State, St.XgkickRequestPending, RCX);
            x.Mov32(RAX, Reg.State, St.XgkickMarkRest);
            x.Neg32(RAX);
            x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
            x.PatchRel32(none, x.Position);
        }

        // ---- the extent walk (smartV2), called from a store's test ----
        // RSI the run state, R12 data memory; ExtentStart = the cursor, ExtentLen = the qwords
        // from it to the end of the EOP packet the tags lead to (capped at all 1024). The tags
        // are read as the drain's packet loader reads them. Touches RAX, RCX, RDX, R8, R9, R11.
        internal static long XgkickExtentEntry;

        private static void EmitXgkickExtentRoutine(X64Emitter x)
        {
            x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
            x.MovMem32(Reg.State, St.XgkickExtentStart, RAX);
            x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
            x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
            var done = new System.Collections.Generic.List<int>();
            var full = new System.Collections.Generic.List<int>();
            done.Add(x.JnzRel32Placeholder());                  // inside the EOP packet already
            int walk = x.Position;
            x.Cmp32Imm(RCX, 1024); full.Add(x.JaeRel32Placeholder());
            x.MovReg32Reg32(RDX, RAX);
            x.Add32RegReg(RDX, RCX);
            x.And32Imm(RDX, 0x3FF);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, Reg.Data);
            x.Mov64(R8, RDX, 0);                                // the tag's low half
            x.MovReg32Reg32(R9, R8);
            x.And32Imm(R9, 0x7FFF);                             // NLOOP
            x.MovReg64Reg64(RDX, R8);
            x.Shr64Imm(RDX, 58);
            x.And32Imm(RDX, 3);                                 // FLG
            x.Cmp32Imm(RDX, 2);
            int nloopOnly = x.JaeRel32Placeholder();
            x.MovReg64Reg64(R11, R8);
            x.Shr64Imm(R11, 60);                                // NREG, 0 = 16
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R11, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.Imul32RegReg(R9, R11);
            x.Cmp32Imm(RDX, 1);
            int packed = x.JnzRel32Placeholder();
            x.Add32Imm(R9, 1);
            x.Shr32Imm(R9, 1);
            x.PatchRel32(packed, x.Position);
            x.PatchRel32(nloopOnly, x.Position);
            x.Add32Imm(R9, 1);                                  // the packet: its tag and payload
            x.Add32RegReg(RCX, R9);
            x.Test32Imm(R8, 0x8000); done.Add(x.JnzRel32Placeholder());   // EOP
            x.Cmp32Imm(R9, 1024); full.Add(x.JaeRel32Placeholder());     // the transfer ends there
            x.PatchRel32(x.JmpRel32Placeholder(), walk);
            foreach (int j in full) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RCX, 1024);
            foreach (int j in done) x.PatchRel32(j, x.Position);
            x.Cmp32Imm(RCX, 1024);
            int within = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RCX, 1024);
            x.PatchRel32(within, x.Position);
            x.MovMem32(Reg.State, St.XgkickExtentLen, RCX);
            x.Ret();
        }

        // [0] the GIF's runtime state (PublishGifNativeEntries), 0 until it is published.
        internal static readonly long* XgkickNativeCells = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);

        // TransferXgkick(force) with VU1 not running ahead of the EE (the forced drain a
        // superseding kick does): the staged prefix, then every packet to the transfer's
        // EOP read where it lies in data memory, each run (up to the wrap) through the PATH1
        // publish as not the transfer's last batch (XgkickTransferable -1 around them all;
        // the value is back before the GIF's end-of-transfer step). Its loop's two ends --
        // an oversized tag, 0xFFFF qwords streamed -- as there. Inside the drain's frame
        // (RSP 16-aligned); RSI the run state, R12 data memory, RBP the routines, RBX VU1's
        // registers. Volatile registers clobbered.
        private static void EmitXgkickForceDrain(X64Emitter x)
        {
            const int SStreamed = 32, SChunk = 36, STransferable = 40;
            x.SubRspImm32(48);
            x.Mov32(RAX, Reg.State, St.XgkickTransferable);
            x.MovMem32(X64Reg.RSP, STransferable, RAX);
            x.MovMem32Imm32(Reg.State, St.XgkickTransferable, -1);

            // The prefix a credit-paced drain staged and has not published.
            x.Mov32(RCX, Reg.State, St.XgkickStagingQwords);
            x.Test32RegReg(RCX, RCX);
            int noStaged = x.JzRel32Placeholder();
            x.Mov64(RDX, Reg.State, St.XgkickStagingBase);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);
            x.PatchRel32(noStaged, x.Position);
            x.MovMem32Imm32(X64Reg.RSP, SStreamed, 0);

            var done = new System.Collections.Generic.List<int>();
            int loop = x.Position;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            done.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm32(X64Reg.RSP, SStreamed, 0xFFFF);
            int overflow = x.JgRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.XgkickQwordsRemaining);
            x.Test32RegReg(RAX, RAX);
            int have = x.JnzRel32Placeholder();

            // LoadNextXgkickPacket: the tag at the cursor.
            x.Mov32(RCX, Reg.State, St.XgkickQwordAddress);
            x.Shl32Imm(RCX, 4);
            x.Mov64BaseIndex(RDX, Reg.Data, RCX);                        // the tag's low half
            x.MovReg32Reg32(RAX, RDX);
            x.And32Imm(RAX, 0x7FFF);                                     // NLOOP
            x.MovReg64Reg64(R8, RDX);
            x.Shr64Imm(R8, 58);
            x.And32Imm(R8, 3);                                           // FLG
            x.Cmp32Imm(R8, 2);
            int nloopOnly = x.JaeRel32Placeholder();
            x.MovReg64Reg64(R9, RDX);
            x.Shr64Imm(R9, 60);                                          // NREG, 0 = 16
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R9, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.Imul32RegReg(RAX, R9);
            x.Cmp32Imm(R8, 1);
            int packed = x.JnzRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.Shr32Imm(RAX, 1);
            x.PatchRel32(packed, x.Position);
            x.PatchRel32(nloopOnly, x.Position);
            x.Add32Imm(RAX, 1);                                          // the packet: tag + payload
            x.Cmp32Imm(RAX, 1024);
            int tooBig = x.JaeRel32Placeholder();
            x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RAX);
            x.Xor32RegReg(RCX, RCX);
            x.Test32Imm(RDX, 0x8000);
            x.SetccReg8(0x95, RCX);                                      // EOP
            x.MovMem32(Reg.State, St.XgkickEndPacket, RCX);

            // The run: the packet's rest, up to the data-memory wrap.
            x.PatchRel32(have, x.Position);
            x.MovReg32Imm32(RCX, 1024);
            x.Sub32(RCX, Reg.State, St.XgkickQwordAddress);
            x.Cmp32RegReg(RAX, RCX);
            x.Cmovg32RegReg(RAX, RCX);
            x.MovMem32(X64Reg.RSP, SChunk, RAX);
            x.MovReg32Reg32(RCX, RAX);
            x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, Reg.Data);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 0);
            x.Mov32(RAX, X64Reg.RSP, SChunk);
            x.Mov32(RCX, Reg.State, St.XgkickQwordAddress);
            x.Add32RegReg(RCX, RAX);
            x.And32Imm(RCX, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, RCX);
            x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
            x.Sub32RegReg(RCX, RAX);
            x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RCX);
            x.Add32MemReg(X64Reg.RSP, SStreamed, RAX);
            x.Test32RegReg(RCX, RCX);
            x.PatchRel32(x.JnzRel32Placeholder(), loop);
            x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
            x.PatchRel32(x.JzRel32Placeholder(), loop);
            // The EOP packet is out: the transfer ends.
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int ended = x.JmpRel32Placeholder();

            // A tag of 1024 qwords or more: the transfer is dropped.
            x.PatchRel32(tooBig, x.Position);
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));

            // EndPath1XgkickTransfer: it retires PATH1 only while PATH1 is the active path.
            x.PatchRel32(ended, x.Position);
            x.Mov32(RAX, X64Reg.RSP, STransferable);
            x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
            x.MovReg64Imm64(RAX, (long)XgkickNativeCells);
            x.Mov64(RAX, RAX, 0);
            x.CmpMem32Imm8(RAX, (int)System.Runtime.InteropServices.Marshal.OffsetOf<PX86.PS2Emulator.HWController.GifRuntimeState>(
                nameof(PX86.PS2Emulator.HWController.GifRuntimeState.ActivePath)), 1);
            done.Add(x.JnzRel32Placeholder());
            x.MovReg64Imm64(RAX, NativeXgkickEndTransferEntry);
            x.CallReg(RAX);
            done.Add(x.JmpRel32Placeholder());

            // 0xFFFF qwords streamed with no EOP: stopped, PATH1 left as it is.
            x.PatchRel32(overflow, x.Position);
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));

            foreach (int j in done) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, X64Reg.RSP, STransferable);
            x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
            x.AddRspImm32(48);
        }

        // The recorded kick armed: its transfer starts at the request's address. Clobbers RAX.
        private static void EmitArmXgkick(X64Emitter x)
        {
            x.MovMem32Imm32(Reg.State, St.XgkickRequestPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 1);
            x.Mov32(RAX, Reg.State, St.XgkickRequestAddress);
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, RAX);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 1);
            // This cycle's credit: the per-cycle pay skipped it, nothing being armed yet.
            x.MovMem32Imm32(Reg.State, St.XgkickCycleCredit, 1);
            x.OrMem32Imm32(Reg.Vu, Vu.VPU_STAT, 0x1000);
        }

        private static void EmitXgkickDrain(X64Emitter x, bool cdi = false, bool admissionCache = false)
        {
            // Any drain takes the transfer up to now: a skipped store's mark is spent.
            x.MovMem64Imm32(Reg.State, St.XgkickMarkTime, 0);
            // ---- mid-packet, FIFO known free ----
            // What the loop below does when nothing is being armed, the GIF's admission is
            // known open, and the credit's qwords end before the packet, the data-memory wrap
            // and the publish batch: one staging copy and the cursor, then the loop's own exit
            // (the credit left is under one qword). Every field is left as the loop leaves it.
            // Called before nearly every store while a transfer streams, so this is the
            // drain's common case.
            // First, a kick recorded and nothing in flight: it only arms here, as one cycle's credit
            // is less than a qword's -- the loop would leave with nothing transferred.
            var full = new System.Collections.Generic.List<int>(8);
            if (!cdi && VU1.XgkickCyclesPerQword > 1)
            {
                x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                int noRequest = x.JzRel32Placeholder();
                x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
                full.Add(x.JnzRel32Placeholder());
                x.CmpMem64Imm8(Reg.State, St.GifCanAcceptPath1, 0);
                full.Add(x.JzRel32Placeholder());
                EmitArmXgkick(x);
                x.Xor32RegReg(RAX, RAX);
                x.MovMem32(Reg.State, St.XgkickDrainDue, RAX);
                x.MovMem32(Reg.State, St.XgkickStreamed, RAX);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
                x.PatchRel32(noRequest, x.Position);
            }
            if (admissionCache)
            {
                x.CmpMem32Imm8(Reg.State, St.XgkickAdmissionOpen, 0);
                full.Add(x.JzRel32Placeholder());
                if (cdi || VU1.XgkickCyclesPerQword <= 1)
                {
                    x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                    full.Add(x.JnzRel32Placeholder());
                }
                x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
                full.Add(x.JzRel32Placeholder());
                x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
                x.Sar32Imm(RAX, CreditShift);                       // qwords the credit pays for
                x.Cmp32Imm(RAX, 0);
                full.Add(x.JleRel32Placeholder());
                x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
                x.Cmp32RegReg(RAX, RCX);                            // they end before the packet
                full.Add(x.JgeRel32Placeholder());
                x.Mov32(R11, Reg.State, St.XgkickQwordAddress);
                x.MovReg32Imm32(RDX, 1024);
                x.Sub32RegReg(RDX, R11);
                x.Cmp32RegReg(RAX, RDX);                            // and before the wrap
                full.Add(x.JgeRel32Placeholder());
                x.Mov32(R8, Reg.State, St.XgkickStagingQwords);
                x.MovReg32Reg32(R9, R8);
                x.Add32RegReg(R9, RAX);
                x.Cmp32Imm(R9, VU1.XgkickPublishBatchQwords);       // and below the batch
                full.Add(x.JgeRel32Placeholder());
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RCX);
                x.MovReg32Reg32(RDX, R11);
                x.Shl64Imm(RDX, 4);
                x.Add64RegReg(RDX, Reg.Data);
                x.Shl64Imm(R8, 4);
                x.Mov64(RCX, Reg.State, St.XgkickStagingBase);
                x.Add64RegReg(R8, RCX);
                x.MovReg32Reg32(RCX, RAX);
                x.Shl64Imm(RCX, 4);
                x.Add64RegReg(RDX, RCX);
                x.Add64RegReg(R8, RCX);
                x.Neg64(RCX);
                EmitQwordCopy(x, R8, RDX);
                x.MovMem32(Reg.State, St.XgkickStagingQwords, R9);
                x.Add32RegReg(R11, RAX);
                x.And32Imm(R11, 0x3FF);
                x.MovMem32(Reg.State, St.XgkickQwordAddress, R11);
                x.MovMem32(Reg.State, St.XgkickStreamed, RAX);
                x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
                x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 0);
                x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);
                x.Shl32Imm(RAX, CreditShift);
                x.Mov32(RCX, Reg.State, St.XgkickCycleCredit);
                x.Sub32RegReg(RCX, RAX);
                x.MovMem32(Reg.State, St.XgkickCycleCredit, RCX);
                x.MovReg32Imm32(RAX, 1);
                x.Ret();
            }
            foreach (int f in full)
                x.PatchRel32(f, x.Position);

            // Called, not jumped to, so it owns a Windows call frame: 32 bytes of home
            // area for the GIF admission entry and the publish thunk. Without it those
            // callees would write their home area straight over the return addresses of
            // this routine and of AdvanceCycle above it. 48 is a multiple of 16, so the
            // alignment every caller established is preserved, and the 16 bytes above
            // the home area hold R10.
            //
            // Preserve the chain's R10 across GIF calls, whose Windows ABI permits
            // clobbering it. Linear CDI links use fixed cache offsets; dispatch and
            // computed targets still use R10 as a slot pointer.
            x.SubRspImm32(48);
            x.MovMem64(X64Reg.RSP, 32, Reg.Pair);

            // The admission test is emitted code the GIF builds at its own init. In
            // a build where it does not exist there is nothing to call, so the drain
            // is the managed one -- the same sequence, just not emitted.
            x.Mov64(RAX, Reg.State, St.GifCanAcceptPath1);
            x.Cmp64Imm(RAX, 0);
            int noNativeGif = x.JzRel32Placeholder();

            // ---- arming ----
            // An XGKICK pair recorded its request and left the arming to here (QueueXgkick
            // and ArmNativeXgkick, once per XGKICK instruction). Only a kick that supersedes
            // a transfer still in flight leaves: that is the GIF flush of the old one.
            x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
            int notArming = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int superseding = x.JnzRel32Placeholder();
            int armNew = x.Position;
            EmitArmXgkick(x);
            int armed = x.JmpRel32Placeholder();
            x.PatchRel32(superseding, x.Position);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            // The kick supersedes a transfer still in flight: that one drains whole first
            // (TransferXgkick(force)), emitted below, then this one arms as above. Managed
            // only before the GIF published its state here, or with VU1 on its own thread.
            x.MovReg64Imm64(RAX, (long)XgkickNativeCells);
            x.CmpMem64Imm8(RAX, 0, 0);
            int supersedeManaged = x.JzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.HWController.Vif.SchedulerNative);
            x.CmpMem32Imm8(RAX, 12, 0);                          // VU1 thread enabled
            int supersedeManaged2 = x.JnzRel32Placeholder();
            EmitXgkickForceDrain(x);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), armNew);
            x.PatchRel32(supersedeManaged, x.Position);
            x.PatchRel32(supersedeManaged2, x.Position);
            EmitCallRoutine(x, Routine.ManagedXgkickArm);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.PatchRel32(armed, x.Position);
            x.PatchRel32(notArming, x.Position);

            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);

            // if (!xgkickEnabled) return true;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int nothingInFlight = x.JzRel32Placeholder();

            x.MovMem32Imm32(Reg.State, St.XgkickStreamed, 0);

            // Packet merging: whole non-EOP packets the GIF would take straight away are deferred
            // (XgkickMergeQwords from XgkickMergeStart) and published together by the flush below,
            // before anything else the loop does with the GIF and before it leaves. The publish
            // stops at a packet boundary where a separate publication would not have gone on as
            // this one does; the flush then rewinds the cursor to the first packet it did not
            // take, and the loop carries on from there exactly as it would have.
            bool merge = !cdi;
            var eopJoined = new System.Collections.Generic.List<int>();
            var callFlush = new System.Collections.Generic.List<int>();

            // ---- while (enabled && credit >= XgkickCyclesPerQword) ----
            int loopTop = x.Position;
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int loopEnabledDone = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickCyclesPerQword);
            int loopCreditDone = x.JlRel32Placeholder();

            x.Mov32(RAX, Reg.State, St.XgkickStreamed);
            x.Cmp32Imm(RAX, 0xFFFF);
            int withinBound = x.JleRel32Placeholder();
            if (merge)
            {
                // The bound counts deferred packets: publish them first (a rewind lowers it).
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                int nothingDeferred = x.JzRel32Placeholder();
                callFlush.Add(x.CallRel32Placeholder());
                x.Test64RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loopTop);
                x.PatchRel32(nothingDeferred, x.Position);
            }
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int boundToDone = x.JmpRel32Placeholder();
            x.PatchRel32(withinBound, x.Position);

            // ---- the packet's tag, when the previous one is spent ----
            x.CmpMem32Imm8(Reg.State, St.XgkickQwordsRemaining, 0);
            int havePacket = x.JnzRel32Placeholder();
            int zeroSizedPacket = EmitLoadNextXgkickPacket(x, merge ? () =>
            {
                // An oversized tag ends the transfer: the deferred packets go first.
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                int nothingDeferred = x.JzRel32Placeholder();
                callFlush.Add(x.CallRel32Placeholder());
                x.Test64RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loopTop);
                x.PatchRel32(nothingDeferred, x.Position);
            } : null);
            x.PatchRel32(havePacket, x.Position);

            // ---- admission ----
            int admissionTop = x.Position;
            int knownOpen = -1;
            if (admissionCache)
            {
                // Known wholly open since the last publication (the fast path's own test): the
                // call would return the whole window.
                x.MovReg32Imm32(RAX, 0x7FFF);
                x.CmpMem32Imm8(Reg.State, St.XgkickAdmissionOpen, 0);
                knownOpen = x.JnzRel32Placeholder();
            }
            x.Mov64(RAX, Reg.State, St.GifCanAcceptPath1);
            x.CallReg(RAX);
            // CanAcceptPath1X86 returns available qword credit. With nothing queued at the
            // GIF (the whole 16-qword FIFO free) the GS takes PATH1 as fast as it arrives:
            // the packet stages on to its batch. Otherwise qwords already staged by this
            // XGKICK consume that credit even before publication.
            x.Cmp32Imm(RAX, 16);
            int fifoBusy = x.JlRel32Placeholder();
            if (admissionCache)
            {
                x.Mov32(R9, Reg.State, St.XgkickAdmissionAllowed);
                x.MovMem32(Reg.State, St.XgkickAdmissionOpen, R9);
            }
            x.MovReg32Imm32(RAX, 0x7FFF);
            int fifoOpen = x.JmpRel32Placeholder();
            x.PatchRel32(fifoBusy, x.Position);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.Mov32(R9, Reg.State, St.XgkickStagingQwords);
            x.Sub32RegReg(RAX, R9);
            x.PatchRel32(fifoOpen, x.Position);
            x.Cmp32Imm(RAX, 0);
            int gifFull = x.JleRel32Placeholder();
            if (knownOpen >= 0) x.PatchRel32(knownOpen, x.Position);
            x.MovReg32Reg32(R9, RAX); // preserve admission credit

            // transferable = min(remaining, cycle credit, GIF admission credit)
            x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
            x.Sar32Imm(RAX, CreditShift);
            x.Mov32(RCX, Reg.State, St.XgkickQwordsRemaining);
            x.Cmp32RegReg(RAX, RCX);
            int creditIsSmaller = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, RCX);
            x.PatchRel32(creditIsSmaller, x.Position);
            x.Cmp32RegReg(RAX, R9);
            int admissionIsLarger = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, R9);
            x.PatchRel32(admissionIsLarger, x.Position);

            // wrapQwords = 1024 - qwordAddress, kept in R11D for the boundary test.
            x.MovReg32Imm32(R11, 1024);
            x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
            x.Sub32RegReg(R11, RDX);
            x.Cmp32RegReg(RAX, R11);
            int noWrapClamp = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, R11);
            x.PatchRel32(noWrapClamp, x.Position);

            int lastAlone = -1;
            if (merge)
            {
                // The transfer's last (EOP) packet with none deferred before it and none given
                // back goes out alone, whatever its tag holds.
                x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
                int notLast = x.JzRel32Placeholder();
                x.Mov32(RDX, Reg.State, St.XgkickMergeQwords);
                x.Or32(RDX, Reg.State, St.XgkickMergeSkip);
                lastAlone = x.JzRel32Placeholder();
                x.PatchRel32(notLast, x.Position);
                // Deferrable: the GIF wholly open (no admission limit), nothing staged, the whole
                // packet transferable now, before the wrap, and not the transfer's last (EOP).
                var notDeferrable = new System.Collections.Generic.List<int>();
                x.Cmp32Imm(R9, 0x7FFF); notDeferrable.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(Reg.State, St.XgkickStagingQwords, 0); notDeferrable.Add(x.JnzRel32Placeholder());
                x.Cmp32RegReg(RAX, RCX); notDeferrable.Add(x.JnzRel32Placeholder());
                x.Cmp32RegReg(RAX, R11); notDeferrable.Add(x.JgeRel32Placeholder());
                x.Cmp32Imm(RAX, 0); notDeferrable.Add(x.JleRel32Placeholder());
                // Its tag (at the cursor): PACKED with every descriptor batchable -- anything else
                // the publish would give back.
                x.Push(RAX); x.Push(RCX);
                var tagRefused = new System.Collections.Generic.List<int>();
                x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
                x.Shl64Imm(RDX, 4);
                x.Add64RegReg(RDX, Reg.Data);
                x.Mov64(R8, RDX, 0);                                // the tag's low half
                x.MovReg64Reg64(RCX, R8);
                x.Shr64Imm(RCX, 58);
                x.Test32Imm(RCX, 3); tagRefused.Add(x.JnzRel32Placeholder());
                x.Shr64Imm(R8, 60);                                 // NREG, 0 = 16
                x.Test64RegReg(R8, R8);
                int nregGiven = x.JnzRel32Placeholder();
                x.MovReg32Imm32(R8, 16);
                x.PatchRel32(nregGiven, x.Position);
                x.Mov64(RDX, RDX, 8);                               // the register list
                x.Cmp32Imm(R8, 1);
                int several = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RDX);
                x.And32Imm(RCX, 0xF);
                x.Cmp32Imm(RCX, 0xF); tagRefused.Add(x.JeRel32Placeholder());
                x.PatchRel32(several, x.Position);
                x.MovReg64Imm64(RAX, (long)MergeBatchable);
                int descTop = x.Position;
                x.MovReg32Reg32(RCX, RDX);
                x.And32Imm(RCX, 0xF);
                x.Movzx32FromMem8BaseIndexDisp(RCX, RAX, RCX, 0);
                x.Test32Imm(RCX, 1); tagRefused.Add(x.JzRel32Placeholder());
                x.Shr64Imm(RDX, 4);
                x.Sub32Imm(R8, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), descTop);
                x.Pop(RCX); x.Pop(RAX);
                int tagNative = x.JmpRel32Placeholder();
                foreach (int j in tagRefused) x.PatchRel32(j, x.Position);
                x.Pop(RCX); x.Pop(RAX);
                notDeferrable.Add(x.JmpRel32Placeholder());
                x.PatchRel32(tagNative, x.Position);
                // The packet a rewind gave back goes out on its own, once.
                x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
                x.Add32Imm(RDX, 1);
                x.Cmp32(RDX, Reg.State, St.XgkickMergeSkip);
                int notSkipped = x.JnzRel32Placeholder();
                x.MovMem32Imm32(Reg.State, St.XgkickMergeSkip, 0);
                notDeferrable.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notSkipped, x.Position);
                // The transfer's last (EOP) packet behind deferred ones joins them: one
                // publication, told it is the last (MergeMode 2), instead of the flush and this
                // packet's own. The publication gives it back (the rewind below) where its own
                // would not have gone on as this one does; taken, the transfer is over exactly
                // as after that publication. Alone it goes out as before.
                x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
                int notEop = x.JzRel32Placeholder();
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                notDeferrable.Add(x.JzRel32Placeholder());
                x.Add32MemReg(Reg.State, St.XgkickMergeQwords, RAX);
                x.MovMem32(Reg.State, St.XgkickMergeEop, RAX);
                x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
                EmitAdvanceXgkickCursor(x);
                x.MovMem32Imm32(Reg.State, St.XgkickMergeFinal, 1);
                callFlush.Add(x.CallRel32Placeholder());
                x.Test64RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loopTop);
                x.MovMem32Imm32(Reg.State, St.XgkickBoundary, 1);
                x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);
                x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
                x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
                x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
                eopJoined.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notEop, x.Position);
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                int haveStart = x.JnzRel32Placeholder();
                x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
                x.MovMem32(Reg.State, St.XgkickMergeStart, RDX);
                x.PatchRel32(haveStart, x.Position);
                x.Mov32(RDX, Reg.State, St.XgkickMergeQwords);
                x.MovMem32(Reg.State, St.XgkickMergeLast, RDX);
                x.Add32MemReg(Reg.State, St.XgkickMergeQwords, RAX);
                x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
                EmitAdvanceXgkickCursor(x);
                EmitDeferNextPackets(x, loopTop);
                // Not deferrable with packets deferred: they go first, then this one is taken
                // afresh -- its admission asked again (or, after a rewind, from the loop's top).
                foreach (int j in notDeferrable) x.PatchRel32(j, x.Position);
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                int nothingDeferred = x.JzRel32Placeholder();
                callFlush.Add(x.CallRel32Placeholder());
                x.Test64RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loopTop);
                x.PatchRel32(x.JmpRel32Placeholder(), admissionTop);
                x.PatchRel32(nothingDeferred, x.Position);
                // Restore what the test clobbered: RAX transferable (recomputed by the original path).
                x.PatchRel32(lastAlone, x.Position);
            }

            x.Cmp32Imm(RAX, 0);
            int nothingTransferable = x.JleRel32Placeholder();

            // reachesPacketBoundary || reachesWrapBoundary, as one flag: either one
            // publishes the batch rather than accumulating into it.
            x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
            x.MovReg32Imm32(RDX, 1);
            x.Cmp32RegReg(RAX, RCX);
            int packetBoundary = x.JzRel32Placeholder();
            x.Cmp32RegReg(RAX, R11);
            int wrapBoundary = x.JzRel32Placeholder();
            x.Xor32RegReg(RDX, RDX);
            x.PatchRel32(packetBoundary, x.Position);
            x.PatchRel32(wrapBoundary, x.Position);
            x.MovMem32(Reg.State, St.XgkickBoundary, RDX);

            // ---- publish straight out of data memory ----
            // Nothing withheld ahead of this chunk and it goes out right now (a boundary,
            // or a full batch): the GIF reads it in place from data memory during the
            // call, before the microprogram can touch it again, so there is nothing to
            // stage. Only a chunk that is withheld, or rides behind a withheld prefix,
            // is copied.
            x.CmpMem32Imm8(Reg.State, St.XgkickStagingQwords, 0);
            int prefixWithheld = x.JnzRel32Placeholder();
            x.Test32RegReg(RDX, RDX);
            int directAtBoundary = x.JnzRel32Placeholder();
            x.Cmp32Imm(RAX, VU1.XgkickPublishBatchQwords);
            int belowBatch = x.JlRel32Placeholder();
            x.PatchRel32(directAtBoundary, x.Position);
            x.Mov32(RDX, Reg.State, St.XgkickQwordAddress);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, Reg.Data);
            x.MovReg32Reg32(RCX, RAX);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            // Unknown across the publish unless the emitted publish reports the GIF still
            // fully open on its way out (the managed one never does).
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            int directPublished = x.JmpRel32Placeholder();
            x.PatchRel32(prefixWithheld, x.Position);
            x.PatchRel32(belowBatch, x.Position);

            // ---- stage the qwords ----
            // Copied out of mutable data memory the moment the range is credit
            // eligible, whether or not it is published yet: the microprogram may
            // overwrite it before the batch goes out.
            x.Mov32(R8, Reg.State, St.XgkickQwordAddress);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R8, Reg.Data);
            x.Mov32(R9, Reg.State, St.XgkickStagingQwords);
            x.Shl64Imm(R9, 4);
            x.Mov64(RDX, Reg.State, St.XgkickStagingBase);
            x.Add64RegReg(R9, RDX);
            x.MovReg32Reg32(RCX, RAX);
            x.Shl64Imm(RCX, 4);
            x.Add64RegReg(R8, RCX);
            x.Add64RegReg(R9, RCX);
            x.Neg64(RCX);
            EmitQwordCopy(x, R9, R8);

            x.Mov32(RAX, Reg.State, St.XgkickStagingQwords);
            x.Add32(RAX, Reg.State, St.XgkickTransferable);
            x.MovMem32(Reg.State, St.XgkickStagingQwords, RAX);

            // ---- hold the batch, or publish it ----
            x.CmpMem32Imm8(Reg.State, St.XgkickBoundary, 0);
            int publishBatch = x.JnzRel32Placeholder();
            x.Cmp32Imm(RAX, VU1.XgkickPublishBatchQwords);
            int batchFull = x.JgeRel32Placeholder();

            // Withheld: advance over what was staged and keep accumulating. The
            // packet cannot have ended here -- that is a boundary.
            EmitAdvanceXgkickCursor(x);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            x.PatchRel32(publishBatch, x.Position);
            x.PatchRel32(batchFull, x.Position);

            // Publish(stagedQwords, staging): the GIF consumes the staged batch in place.
            x.MovReg32Reg32(RCX, RAX);
            x.Mov64(RDX, Reg.State, St.XgkickStagingBase);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            EmitCallRoutine(x, Routine.ManagedXgkickPublish);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            x.PatchRel32(directPublished, x.Position);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);

            EmitAdvanceXgkickCursor(x);

            // End of packet with EOP set: the transfer is over.
            x.CmpMem32Imm8(Reg.State, St.XgkickQwordsRemaining, 0);
            int packetContinues = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickEndPacket, 0);
            int notFinalPacket = x.JzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int transferComplete = x.JmpRel32Placeholder();

            x.PatchRel32(packetContinues, x.Position);
            x.PatchRel32(notFinalPacket, x.Position);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            // ---- results ----
            if (merge)
            {
                // Leaving with packets deferred: publish them; a rewind gives credit back.
                x.PatchRel32(loopEnabledDone, x.Position);
                x.PatchRel32(loopCreditDone, x.Position);
                x.CmpMem32Imm8(Reg.State, St.XgkickMergeQwords, 0);
                int nothingDeferred = x.JzRel32Placeholder();
                callFlush.Add(x.CallRel32Placeholder());
                x.Test64RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loopTop);
                x.PatchRel32(nothingDeferred, x.Position);
            }
            x.PatchRel32(nothingInFlight, x.Position);
            if (!merge)
            {
                x.PatchRel32(loopEnabledDone, x.Position);
                x.PatchRel32(loopCreditDone, x.Position);
            }
            x.PatchRel32(boundToDone, x.Position);
            x.PatchRel32(zeroSizedPacket, x.Position);
            x.PatchRel32(nothingTransferable, x.Position);
            x.PatchRel32(transferComplete, x.Position);
            foreach (int j in eopJoined) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 1);
            int drainDone = x.JmpRel32Placeholder();

            x.PatchRel32(gifFull, x.Position);
            x.Xor32RegReg(RAX, RAX);
            int gifFullDone = x.JmpRel32Placeholder();

            x.PatchRel32(noNativeGif, x.Position);
            if (cdi) x.MovdquStore(Reg.Vu, Vu.FmacPipe, Reg.FmacXmm);
            EmitCallRoutine(x, Routine.ManagedXgkick);
            if (cdi) x.MovdquLoad(Reg.FmacXmm, Reg.Vu, Vu.FmacPipe);
            if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);

            x.PatchRel32(drainDone, x.Position);
            x.PatchRel32(gifFullDone, x.Position);
            x.Mov64(Reg.Pair, X64Reg.RSP, 32);
            x.AddRspImm32(48);
            x.Ret();

            if (merge)
            {
                // ---- flush: publish the deferred packets (EAX = 1 when it rewound) ----
                // Told it is not the transfer's last batch (XgkickTransferable -1) and to stop at
                // a packet boundary it would not have crossed as separate publications; what it
                // did not take is given back to the cursor, the credit and the stream count.
                int flush = x.Position;
                foreach (int c in callFlush) x.PatchRel32(c, flush);
                x.SubRspImm32(40);
                x.Mov32(RAX, Reg.State, St.XgkickTransferable);
                x.MovMem32(X64Reg.RSP, 32, RAX);
                x.MovMem32Imm32(Reg.State, St.XgkickTransferable, -1);
                x.Mov32(RAX, Reg.State, St.XgkickMergeFinal);
                x.Add32Imm(RAX, 1);
                x.MovMem32(Reg.State, St.XgkickMergeMode, RAX);   // 1, or 2: the last is the EOP packet
                x.MovMem32Imm32(Reg.State, St.XgkickMergeFinal, 0);
                x.Mov32(RCX, Reg.State, St.XgkickMergeQwords);
                x.MovMem32(Reg.State, St.XgkickPublishTaken, RCX);
                x.Mov32(RDX, Reg.State, St.XgkickMergeStart);
                x.Shl64Imm(RDX, 4);
                x.Add64RegReg(RDX, Reg.Data);
                if (admissionCache) x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
                EmitCallRoutine(x, Routine.ManagedXgkickPublish);
                x.MovMem32Imm32(Reg.State, St.XgkickMergeMode, 0);
                x.Mov32(RAX, X64Reg.RSP, 32);
                x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
                x.Mov32(RCX, Reg.State, St.XgkickMergeQwords);
                x.MovMem32Imm32(Reg.State, St.XgkickMergeQwords, 0);
                x.Sub32(RCX, Reg.State, St.XgkickPublishTaken);
                int allTaken = x.JzRel32Placeholder();
                x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
                x.Sub32RegReg(RAX, RCX);
                x.And32Imm(RAX, 0x3FF);
                x.MovMem32(Reg.State, St.XgkickQwordAddress, RAX);
                x.Add32Imm(RAX, 1);
                x.MovMem32(Reg.State, St.XgkickMergeSkip, RAX);
                x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
                x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
                x.Mov32(RAX, Reg.State, St.XgkickStreamed);
                x.Sub32RegReg(RAX, RCX);
                x.MovMem32(Reg.State, St.XgkickStreamed, RAX);
                x.Shl32Imm(RCX, CreditShift);
                x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RCX);
                x.MovReg32Imm32(RAX, 1);
                x.AddRspImm32(40);
                x.Ret();
                x.PatchRel32(allTaken, x.Position);
                x.Xor32RegReg(RAX, RAX);
                x.AddRspImm32(40);
                x.Ret();
            }
        }

        // ---- the packets after a deferred one ----
        // What the loop does with each of them while it goes on deferring: the GIF's
        // admission is the one it just read (nothing published since, so the call returns the
        // same whole window), the tag at the cursor is loaded, the whole packet fits the
        // credit, the data memory before the wrap and is not the transfer's last (EOP), and it
        // is PACKED with every descriptor batchable -- then it joins the batch exactly as the
        // loop's deferral leaves it. Anything else (the stream bound, an EOP, oversized or
        // refused tag, a rewind's skip, too little credit) goes back to the loop's top with
        // nothing touched, where the loop does with it what it always did.
        private static void EmitDeferNextPackets(X64Emitter x, int loopTop)
        {
            var general = new System.Collections.Generic.List<int>();
            int next = x.Position;
            x.CmpMem32Imm8(Reg.State, St.XgkickMergeSkip, 0); general.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm32(Reg.State, St.XgkickStreamed, 0xFFFF); general.Add(x.JgRel32Placeholder());
            x.Mov32(R11, Reg.State, St.XgkickQwordAddress);
            x.MovReg32Reg32(RDX, R11);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, Reg.Data);
            x.Mov64(R8, RDX, 0);                                // the tag's low half
            x.Test32Imm(R8, 0x8000); general.Add(x.JnzRel32Placeholder());   // EOP: the join
            x.MovReg64Reg64(RCX, R8);
            x.Shr64Imm(RCX, 58);
            x.Test32Imm(RCX, 3); general.Add(x.JnzRel32Placeholder());       // not PACKED
            x.MovReg64Reg64(R9, R8);
            x.Shr64Imm(R9, 60);                                 // NREG, 0 = 16
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R9, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.MovReg32Reg32(RAX, R8);
            x.And32Imm(RAX, 0x7FFF);
            x.Imul32RegReg(RAX, R9);
            x.Add32Imm(RAX, 1);                                 // the packet: tag and payload
            x.MovReg32Imm32(RCX, 1024);
            x.Sub32RegReg(RCX, R11);
            x.Cmp32RegReg(RAX, RCX); general.Add(x.JgeRel32Placeholder());   // reaches the wrap (or oversized)
            x.Mov32(RCX, Reg.State, St.XgkickCycleCredit);
            x.Sar32Imm(RCX, CreditShift);
            x.Cmp32RegReg(RAX, RCX); general.Add(x.JgRel32Placeholder());    // more than the credit pays
            x.Mov64(RDX, RDX, 8);                               // the register list
            x.Cmp32Imm(R9, 1);
            int several = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 0xF);
            x.Cmp32Imm(RCX, 0xF); general.Add(x.JeRel32Placeholder());
            x.PatchRel32(several, x.Position);
            x.MovReg64Imm64(R8, (long)MergeBatchable);
            int descTop = x.Position;
            x.MovReg32Reg32(RCX, RDX);
            x.And32Imm(RCX, 0xF);
            x.Movzx32FromMem8BaseIndexDisp(RCX, R8, RCX, 0);
            x.Test32Imm(RCX, 1); general.Add(x.JzRel32Placeholder());
            x.Shr64Imm(RDX, 4);
            x.Sub32Imm(R9, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), descTop);
            // Deferred: the tag's load (remaining = the packet, EOP 0, as it was), the admission
            // window, then the deferral and the cursor over the whole packet.
            x.Mov32(RDX, Reg.State, St.XgkickMergeQwords);
            x.MovMem32(Reg.State, St.XgkickMergeLast, RDX);
            x.Add32RegReg(RDX, RAX);
            x.MovMem32(Reg.State, St.XgkickMergeQwords, RDX);
            x.MovMem32(Reg.State, St.XgkickTransferable, RAX);
            x.Add32RegReg(R11, RAX);
            x.And32Imm(R11, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, R11);
            x.Add32MemReg(Reg.State, St.XgkickStreamed, RAX);
            x.Shl32Imm(RAX, CreditShift);
            x.Neg32(RAX);
            x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), next);
            foreach (int j in general) x.PatchRel32(j, loopTop);
        }

        // EAX qwords, at least one, up to the ends to and from; RCX = -their bytes. XMM0-1.
        private static void EmitQwordCopy(X64Emitter x, X64Reg to, X64Reg from)
        {
            x.Test32Imm(RAX, 1);
            int even = x.JzRel32Placeholder();
            x.MovdquLoadBaseIndex(0, from, RCX);
            x.MovdquStoreBaseIndex(to, RCX, 0);
            x.Add64Imm(RCX, 16);
            int done = x.JzRel32Placeholder();
            x.PatchRel32(even, x.Position);
            int top = x.Position;
            x.MovdquLoadBaseIndex(0, from, RCX);
            x.MovdquLoadBaseIndexDisp(1, from, RCX, 16);
            x.MovdquStoreBaseIndex(to, RCX, 0);
            x.MovdquStoreBaseIndexDisp(to, RCX, 16, 1);
            x.Add64Imm(RCX, 32);
            x.PatchRel32(x.JnzRel32Placeholder(), top);
            x.PatchRel32(done, x.Position);
        }

        // qwordAddress += transferable (wrapping the 1024-qword data memory),
        // remaining -= transferable, streamed += transferable, credit -= its cost.
        private static void EmitAdvanceXgkickCursor(X64Emitter x)
        {
            x.Mov32(RCX, Reg.State, St.XgkickTransferable);
            x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
            x.Add32RegReg(RAX, RCX);
            x.And32Imm(RAX, 0x3FF);
            x.MovMem32(Reg.State, St.XgkickQwordAddress, RAX);
            x.Sub32MemReg(Reg.State, St.XgkickQwordsRemaining, RCX);
            x.Add32MemReg(Reg.State, St.XgkickStreamed, RCX);
            x.Shl32Imm(RCX, CreditShift);
            x.Sub32MemReg(Reg.State, St.XgkickCycleCredit, RCX);
        }

        // The GIF tag at the transfer cursor: its qword count into
        // XgkickQwordsRemaining and its EOP into XgkickEndPacket. Returns the
        // placeholder for the one exit the hardware has -- a packet of no qwords,
        // which ends the transfer.
        private static int EmitLoadNextXgkickPacket(X64Emitter x, Action beforeOversized = null)
        {
            // The tag's low half: nloop = tag & 0x7FFF, nreg = tag >> 60 (0 means 16),
            // flg = (tag >> 58) & 3.
            x.Mov32(RAX, Reg.State, St.XgkickQwordAddress);
            x.And32Imm(RAX, 0x3FF);
            x.Shl32Imm(RAX, 4);
            x.Mov64BaseIndex(RCX, Reg.Data, RAX);
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x7FFF);
            x.MovReg64Reg64(R9, RCX);
            x.Shr64Imm(R9, 58);
            x.And32Imm(R9, 3);

            // PACKED, REGLIST and IMAGE payload sizes.
            x.Cmp32Imm(R9, 2);
            int payloadIsNloop = x.JgeRel32Placeholder();
            x.MovReg64Reg64(R8, RCX);
            x.Shr64Imm(R8, 60);
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R8, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.Imul32RegReg(RAX, R8);
            x.Test32RegReg(R9, R9);
            int payloadIsProduct = x.JzRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.Shr32Imm(RAX, 1);
            x.PatchRel32(payloadIsProduct, x.Position);
            x.PatchRel32(payloadIsNloop, x.Position);

            // packetQwords = 1 + payload. PATH1 comes from VU1's 16 KiB data
            // memory, and the reference packet walker cancels an XGKICK when a
            // single tag reaches/exceeds that full window (1024 qwords).
            x.Add32Imm(RAX, 1);
            x.Cmp32Imm(RAX, 1024);
            int sized = x.JlRel32Placeholder();
            beforeOversized?.Invoke();
            x.MovMem32Imm32(Reg.State, St.XgkickEnabled, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickQwordsRemaining, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickEndPacket, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickCountPending, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickStagingQwords, 0);
            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);
            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x1000u));
            int zeroSized = x.JmpRel32Placeholder();

            x.PatchRel32(sized, x.Position);
            x.MovMem32(Reg.State, St.XgkickQwordsRemaining, RAX);
            x.Shr32Imm(RCX, 15);
            x.And32Imm(RCX, 1);
            x.MovMem32(Reg.State, St.XgkickEndPacket, RCX);
            return zeroSized;
        }
    }
}
