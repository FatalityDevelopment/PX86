using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_V2
    {
        // ====================================================================
        //  smartV2's VU0 chain image, entered only through VU0's SmartV2* entrances.
        //
        //  The entrances keep the CD chain's contracts exactly -- SyncX86 runs what VU0
        //  owes the EE, RunX86Pairs an explicit budget, FinishX86/WaitX86 one bounded
        //  slice towards the end of the program (and the M-bit park) -- so the EE's macro
        //  gate, its chain tail and every managed caller are unchanged by the switch.
        //
        //  Dispatch reads the unit's row table, whose rows the VIF cache writes when it
        //  publishes a program; a row with no entry is resolved once by the cache and
        //  dispatch goes round again. A run that ended mid-program resumes where it
        //  left off, through the live gate of the pair it stopped before.
        // ====================================================================
        internal const int PairIndexMask = 511;

        internal static IntPtr SmartV2ChainEntry;
        internal static IntPtr SmartV2RoutineTable;
        internal static bool Initialized => SmartV2ChainEntry != IntPtr.Zero;

        private static VU0 _vu;
        private static GCHandle _dataPin;

        internal const int TouchDistanceStride = 64;
        internal const int TouchDistanceCap = 64;
        internal static byte* TouchDistance;

        // Per pair, from its words alone: which register lanes it keeps (0xFF) or touches
        // (0), whether it ends in an event, and where it can go next (-1 none, -2 unknown).
        private static byte* _touchKeep;
        private static readonly bool[] _touchEvent = new bool[PairIndexMask + 1];
        // The delay pair of an E-bit pair with no event of its own: VU0 stops after it.
        private static readonly bool[] _touchEnd = new bool[PairIndexMask + 1];
        private static readonly int[] _touchNext = new int[PairIndexMask + 1];
        private static readonly int[] _touchTarget = new int[PairIndexMask + 1];
        private static readonly int[] _touchStamp = new int[PairIndexMask + 1];
        // False until the first relaxation (the all-zero table is "always sync").
        private static bool _touchValid;

        // Per pair index, the facts of the last two word pairs seen there (bit 0 of
        // _memoValid: slot 0 holds one, bit 1: slot 1). Flags: 1 event, 2 E bit, 4 branch.
        private static readonly ulong[] _memoWords0 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoWords1 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoTouched0 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoTouched1 = new ulong[PairIndexMask + 1];
        private static readonly byte[] _memoFlags0 = new byte[PairIndexMask + 1];
        private static readonly byte[] _memoFlags1 = new byte[PairIndexMask + 1];
        private static readonly byte[] _memoValid = new byte[PairIndexMask + 1];

        // Byte b -> eight keep lanes: 0xFF where bit j of b is clear, 0 where it is set.
        private static readonly ulong[] KeepLanes = BuildKeepLanes();

        private static ulong[] BuildKeepLanes()
        {
            ulong[] table = new ulong[256];
            for (int b = 0; b < 256; b++)
                for (int j = 0; j < 8; j++)
                    if (((b >> j) & 1) == 0)
                        table[b] |= 0xFFUL << (j * 8);
            return table;
        }

        // Every VF and VI a pair could touch, over-approximated from its fields: more
        // registers only ever means more syncs. VF00 is a constant no pair can change, so
        // nothing a pair does depends on when the EE transfers it: its lane is the distance
        // to the next event alone.
        private static ulong TouchedRegisters(in VU0.VU_ICacheEntry d)
        {
            // VF: the FMAC read/write descriptors (exact per op -- an ACC or I/Q form's spare
            // register fields are opcode bits, not registers). An op the emitters do not
            // support may touch anything.
            ulong touched = FmacVf(d.FmacRead0) | FmacVf(d.FmacRead1) | FmacVf(d.FmacRead2) |
                            FmacVf(d.FmacRead3) | FmacVf(d.FmacUpperWrite) | FmacVf(d.FmacLowerWrite);
            if (d.UpperIndex != global::PX86.MicroUpperAsm.OpIndexes.ASM_UPPER_NOP && !SupportsUpper(d.UpperIndex))
                touched = ~0UL;
            if (!d.I_BIT && d.LowerIndex >= 0)
            {
                if (!SupportsLower(d.LowerIndex))
                    touched = ~0UL;
                touched |= LowerVfTouched(in d);
                touched |= (1UL << (32 + d.L_IS)) | (1UL << (32 + d.L_IT)) | (1UL << (32 + d.L_ID)) | (1UL << 33);
            }
            touched |= 1UL << 32;                  // VI00 is never deferred
            return touched & ~1UL;
        }

        private static ulong FmacVf(uint desc) => (desc & 0x200u) != 0 ? 1UL << (int)(desc & 0x1Fu) : 0;

        // The VF registers a lower op reads or writes. Its FS/FT fields are VI numbers or
        // immediate bits for the integer, branch, flag and memory-of-VI ops: counting them as
        // VF made e.g. IBEQ vi1 "touch" VF01. Any op not listed keeps both fields.
        private static ulong LowerVfTouched(in VU0.VU_ICacheEntry d)
        {
            ulong fs = 1UL << d.L_FS, ft = 1UL << d.L_FT;
            switch (d.LowerIndex)
            {
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQD:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MFIR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MFP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RGET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RNEXT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQRT:
                    return ft;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQD:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MTIR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RINIT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RXOR:
                    return fs;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGEZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGTZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLEZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLTZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADD:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADDI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADDIU:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISUB:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISUBIU:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ILW:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ILWR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISW:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISWR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCGET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCSET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSSET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_WAITP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_WAITQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XGKICK:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XTOP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XITOP:
                    return 0;
                default:
                    // MOVE, MR32, DIV, RSQRT, the EFU ops and anything unknown: both.
                    if (d.LowerIndex >= global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_EATAN &&
                        d.LowerIndex <= global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ESUM)
                        return fs;
                    return fs | ft;
            }
        }

        // A VU0 parked in a spin loop (Builder.SpinIterationCost) repeats the same iteration
        // until something outside it changes a register the loop reads, and the only thing
        // that can is the EE's transfer of that register, which syncs. So while it is parked
        // no other transfer depends on when VU0 runs: the row the EE's gate reads holds 0 for
        // what the loop touches and "as far as a row can say" for the rest. One row per
        // distinct register set, for the life of the process; a set past the capacity simply
        // does not park.
        private const int SpinRowCapacity = 64;
        private static readonly ulong[] _spinRowTouched = new ulong[SpinRowCapacity];
        private static int _spinRowCount;
        private static byte* _spinRows;

        internal static byte* SpinGateRow(ulong touched)
        {
            for (int i = 0; i < _spinRowCount; i++)
                if (_spinRowTouched[i] == touched)
                    return _spinRows + i * TouchDistanceStride;
            if (_spinRowCount == SpinRowCapacity)
                return null;
            byte* row = _spinRows + _spinRowCount * TouchDistanceStride;
            for (int r = 0; r < TouchDistanceStride; r++)
                row[r] = r < 48 && ((touched >> r) & 1) == 0 ? (byte)255 : (byte)0;
            _spinRowTouched[_spinRowCount++] = touched;
            return row;
        }

        // Refresh after the words of [firstPair, endPair) changed: their own facts (and the
        // pair after, whose successors depend on whether this one branches), then the
        // whole table, since a branch carries a change anywhere.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void RefreshTouchDistance(int firstPair, int endPair)
        {
            if (TouchDistance == null || _vu == null)
                return;
            // The words a parked spin was proven from may be the ones that changed.
            _vu.runState->SmartGateRow = 0;
            _vu.runState->ParkRow = 0;
            int hi = Math.Min(PairIndexMask, endPair);
            int lo = Math.Max(0, firstPair);
            bool factsChanged = !_touchValid;
            uint[] code = _vu.CodeMem;
            // The two pairs before lo are read for their E bit and branch only.
            bool prevE = false, prevBranch = false, prevPrevBranch = false;
            byte prevFlags = 0;
            uint prevLower = 0;
            for (int p = lo > 1 ? lo - 2 : 0; p <= hi; p++)
            {
                // A pair's facts are a function of its two words. Code that swaps VU0 programs
                // in and out of the same micro memory constantly: two remembered word
                // pairs per pair index serve the swap without decoding again.
                ulong words = code[p * 2] | ((ulong)code[p * 2 + 1] << 32);
                ulong touched;
                byte flags;
                if ((_memoValid[p] & 1) != 0 && _memoWords0[p] == words)
                {
                    touched = _memoTouched0[p];
                    flags = _memoFlags0[p];
                }
                else if ((_memoValid[p] & 2) != 0 && _memoWords1[p] == words)
                {
                    touched = _memoTouched1[p];
                    flags = _memoFlags1[p];
                }
                else
                {
                    VU0.VU_ICacheEntry d = _vu.DecodeCyclePair(p);

                    touched = TouchedRegisters(d);

                    // VU0 data memory is no event: everything else that reaches it levels
                    // VU0 first (Vif.SyncVu0ToEe: the EE's accesses, VIF0; SPR DMA finishes
                    // it). TOP and ITOP belong to VIF0, which runs on its own.
                    bool memoryPair = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XTOP or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XITOP;
                    // A delay pair ends the line: what follows is the branch's to decide.
                    bool branch = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGEZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGTZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLEZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLTZ;
                    // 8: an unconditional branch (B, BAL); 16: a register jump (JR, JALR).
                    bool always = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL;
                    bool register = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR;
                    flags = (byte)((d.M_BIT || d.T_BIT || d.D_BIT || memoryPair ? 1 : 0) |
                        (d.E_BIT ? 2 : 0) | (branch ? 4 : 0) | (always ? 8 : 0) | (register ? 16 : 0));

                    // The newer word pair takes slot 0; the one it displaces, slot 1.
                    _memoWords1[p] = _memoWords0[p];
                    _memoTouched1[p] = _memoTouched0[p];
                    _memoFlags1[p] = _memoFlags0[p];
                    _memoWords0[p] = words;
                    _memoTouched0[p] = touched;
                    _memoFlags0[p] = flags;
                    _memoValid[p] = (byte)(((_memoValid[p] & 1) << 1) | 1);
                }

                if (p >= lo)
                {
                    // Lane r keeps (0xFF) when the pair does not touch register r (r < 48).
                    ulong* keep = (ulong*)(_touchKeep + p * TouchDistanceStride);
                    for (int k = 0; k < 6; k++)
                    {
                        ulong lanes = KeepLanes[(int)((touched >> (k * 8)) & 0xFFUL)];
                        factsChanged |= keep[k] != lanes;
                        keep[k] = lanes;
                    }
                    factsChanged |= keep[6] != 0 || keep[7] != 0;
                    keep[6] = 0;
                    keep[7] = 0;

                    bool evt = (flags & 1) != 0 || (p > 0 && prevE);
                    bool end = (flags & 1) == 0 && p > 0 && prevE;
                    factsChanged |= _touchEvent[p] != evt || _touchEnd[p] != end;
                    _touchEvent[p] = evt;
                    _touchEnd[p] = end;

                    // A delay pair goes where its branch sends it: the target (an unconditional
                    // one), the fall-through or the target (a conditional one -- the shorter
                    // way decides), or unknown (a register jump, or a branch in a delay pair).
                    int next = p < PairIndexMask ? p + 1 : -2;
                    int target = -1;
                    if (p > 0 && prevBranch)
                    {
                        int imm = (int)(prevLower & 0x7FFu);
                        if ((imm & 0x400) != 0) imm -= 0x800;
                        int branchTarget = (p + imm) & PairIndexMask;   // (p - 1) + 1 + imm
                        if (prevPrevBranch || (prevFlags & 16) != 0)
                            next = -2;
                        else if ((prevFlags & 8) != 0)
                            next = branchTarget;
                        else if (next >= 0)
                            target = branchTarget;
                        else
                            next = -2;
                    }
                    factsChanged |= _touchNext[p] != next || _touchTarget[p] != target;
                    _touchNext[p] = next;
                    _touchTarget[p] = target;
                }
                prevE = (flags & 2) != 0;
                prevPrevBranch = prevBranch;
                prevBranch = (flags & 4) != 0;
                prevFlags = flags;
                prevLower = code[p * 2];
            }
            // Park prediction reads branch kinds and targets too, which the facts above do
            // not cover: every rewritten pair's lines are redone.
            RefreshParkInfo(lo - 70, hi + 2);   // a spin pair reads the two before it
            // Words rewritten with the same registers, events and paths: the table stands.
            if (!factsChanged)
                return;
            bool wasValid = _touchValid;
            _touchValid = true;

            // A row is the shortest way, in pairs, to a pair touching each register (or to
            // an event): one more than the nearer of its successors, 0 where it touches.
            // Branches are followed, so a loop makes rows depend on rows below them: start
            // every row at "never" (255) and relax until nothing moves -- the shortest-path
            // fixed point, reached in a few passes (one per backward edge a shortest way
            // takes). A loop that never touches a register stays at 255 for it: VU0 never
            // reaches that register from there.
            System.Runtime.Intrinsics.Vector128<byte> one = System.Runtime.Intrinsics.Vector128.Create((byte)1);
            System.Runtime.Intrinsics.Vector128<byte> never = System.Runtime.Intrinsics.Vector128.Create((byte)255);
            for (int p = 0; p <= PairIndexMask; p++)
                for (int lane = 0; lane < TouchDistanceStride; lane += 16)
                    System.Runtime.Intrinsics.Vector128.Store(never, TouchDistance + p * TouchDistanceStride + lane);
            // After the first pass a row is redone only when a successor moved since it was
            // last computed (its stamp is this pass or the one before), so the later passes
            // touch the few rows a loop's back edge feeds.
            int[] stamp = _touchStamp;
            for (int p = 0; p <= PairIndexMask; p++)
                stamp[p] = -2;
            bool moved = true;
            for (int pass = 0; moved && pass < 300; pass++)
            {
                moved = false;
                for (int p = PairIndexMask; p >= 0; p--)
                {
                    if (pass > 0)
                    {
                        int n = _touchNext[p], t = _touchTarget[p];
                        if (_touchEvent[p] || n < 0 ||
                            (stamp[n] < pass - 1 && (t < 0 || stamp[t] < pass - 1)))
                            continue;
                    }
                    bool rowMoved = false;
                    byte* row = TouchDistance + p * TouchDistanceStride;
                    byte* keep = _touchKeep + p * TouchDistanceStride;
                    int next = _touchNext[p];
                    int target = _touchTarget[p];
                    bool evt = _touchEvent[p];
                    bool end = _touchEnd[p];
                    for (int lane = 0; lane < TouchDistanceStride; lane += 16)
                    {
                        System.Runtime.Intrinsics.Vector128<byte> value;
                        if (end)
                        {
                            // The program's last pair: what it touches, and nothing after it.
                            // VU0 is stopped from there until a VCALLMS, whose gate finishes it
                            // first; nothing between two syncs sees the moment it stopped (VU0
                            // data, VIF0 and the control registers all level it first).
                            value = System.Runtime.Intrinsics.Vector128.Load(keep + lane);
                        }
                        else if (evt)
                        {
                            value = System.Runtime.Intrinsics.Vector128<byte>.Zero;
                        }
                        else if (next < 0)
                        {
                            // Unknown successor: this pair alone, where it touches nothing.
                            value = one & System.Runtime.Intrinsics.Vector128.Load(keep + lane);
                        }
                        else
                        {
                            System.Runtime.Intrinsics.Vector128<byte> after =
                                System.Runtime.Intrinsics.Vector128.Load(TouchDistance + next * TouchDistanceStride + lane);
                            if (target >= 0)
                                after = System.Runtime.Intrinsics.X86.Sse2.Min(after,
                                    System.Runtime.Intrinsics.Vector128.Load(TouchDistance + target * TouchDistanceStride + lane));
                            value = System.Runtime.Intrinsics.X86.Sse2.AddSaturate(after, one)
                                  & System.Runtime.Intrinsics.Vector128.Load(keep + lane);
                        }
                        if (!System.Runtime.Intrinsics.Vector128.EqualsAll(value, System.Runtime.Intrinsics.Vector128.Load(row + lane)))
                        {
                            System.Runtime.Intrinsics.Vector128.Store(value, row + lane);
                            rowMoved = true;
                        }
                    }
                    if (rowMoved)
                    {
                        stamp[p] = pass;
                        moved = true;
                    }
                }
            }
            if (moved) // (cannot happen: 255 passes bound any shortest way) -- never trust it then
                for (int p = 0; p <= PairIndexMask; p++)
                    for (int lane = 0; lane < TouchDistanceStride; lane += 16)
                        System.Runtime.Intrinsics.Vector128.Store(System.Runtime.Intrinsics.Vector128<byte>.Zero, TouchDistance + p * TouchDistanceStride + lane);
            _ = wasValid;
        }

        // ---- park prediction ---------------------------------------------------------
        // TouchDistance stops at every branch: past it VU0 "may touch anything". A VU0
        // finishing a job right before the spin it waits in for the EE's next go therefore
        // forced a sync on every transfer of the next job's inputs (~4M/s). Per pair,
        // when the straight line from it reaches a conditional VI branch whose fall-through
        // is a spin testing the same VIs (and nothing on the way writes those VIs), the
        // branch and the spin decide on the VI values VU0 holds now. ParkCond is that
        // branch (kind 1 IBEQ / 2 IBNE, is << 8, it << 16), 0 for none; ParkRows the row
        // the EE gate may use when the values say "stay": 0 for every register the line,
        // the branch, its delay pair or the spin touches, 255 for the rest -- VU0 parks
        // before it could touch those, and only an EE write of the VIs (which those rows
        // keep at 0, so it syncs) lets it out. A run's exit evaluates it for the pair it
        // stopped before (RuntimeState.ParkRow / ParkPos); the gate reads that.
        internal static uint* ParkCond;
        internal static byte* ParkRows;
        private static readonly ulong[] _parkWords = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _parkTouched = new ulong[PairIndexMask + 1];
        private static readonly ushort[] _parkViWrite = new ushort[PairIndexMask + 1];
        // Lower op index (-1 with the I bit), its IS/IT and its branch target pair.
        private static readonly int[] _parkOp = new int[PairIndexMask + 1];
        private static readonly int[] _parkIs = new int[PairIndexMask + 1];
        private static readonly int[] _parkIt = new int[PairIndexMask + 1];
        private static readonly int[] _parkTarget = new int[PairIndexMask + 1];
        private static readonly bool[] _parkKnown = new bool[PairIndexMask + 1];
        // The previous word pair's facts at each index: code swapped in and out of the same
        // micro memory alternates between two (the TouchDistance memo does the same).
        private struct ParkFactSet { public ulong Words, Touched; public ushort ViWrite; public int Op, Is, It, Target; public bool Known; }
        private static readonly ParkFactSet[] _parkPrev = new ParkFactSet[PairIndexMask + 1];

        // The VI registers a pair's lower op may write (bit per VI, VI00 never). Unknown
        // ops: all of them.
        private static ushort ViWriteMask(in VU0.VU_ICacheEntry d)
        {
            if (d.I_BIT || d.LowerIndex < 0)
                return 0;
            int bits;
            switch (d.LowerIndex)
            {
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADD:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISUB:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IOR:
                    bits = 1 << (d.L_ID & 15); break;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADDI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IADDIU:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISUBIU:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MTIR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ILW:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ILWR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XTOP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XITOP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQD:
                    bits = 1 << (d.L_IT & 15); break;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQI:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQD:
                    bits = 1 << (d.L_IS & 15); break;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCGET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FMOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSAND:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSOR:
                    bits = (1 << (d.L_IT & 15)) | 2; break;
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGEZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGTZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLEZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLTZ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_DIV:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQRT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RSQRT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_WAITQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_WAITP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_LQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_SQ:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISW:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ISWR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MOVE:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MR32:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MFIR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_MFP:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FCSET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_FSSET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RINIT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RGET:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RNEXT:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_RXOR:
                case global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XGKICK:
                    bits = 0; break;
                default:
                    if (d.LowerIndex >= global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_EATAN &&
                        d.LowerIndex <= global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_ESUM)
                    {
                        bits = 0; break;
                    }
                    bits = 0xFFFF; break;
            }
            return (ushort)(bits & 0xFFFE);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void ParkFacts(int q)
        {
            uint[] code = _vu.CodeMem;
            ulong words = code[q * 2] | ((ulong)code[q * 2 + 1] << 32);
            if (_parkKnown[q] && _parkWords[q] == words)
                return;
            ref ParkFactSet prev = ref _parkPrev[q];
            ParkFactSet cur = new ParkFactSet
            {
                Words = _parkWords[q], Touched = _parkTouched[q], ViWrite = _parkViWrite[q], Op = _parkOp[q],
                Is = _parkIs[q], It = _parkIt[q], Target = _parkTarget[q], Known = _parkKnown[q]
            };
            if (prev.Known && prev.Words == words)
            {
                _parkWords[q] = prev.Words; _parkTouched[q] = prev.Touched; _parkViWrite[q] = prev.ViWrite;
                _parkOp[q] = prev.Op; _parkIs[q] = prev.Is; _parkIt[q] = prev.It; _parkTarget[q] = prev.Target;
                _parkKnown[q] = true;
                prev = cur;
                return;
            }
            prev = cur;
            VU0.VU_ICacheEntry d = _vu.DecodeCyclePair(q);
            _parkWords[q] = words;
            _parkTouched[q] = TouchedRegisters(d);
            _parkViWrite[q] = ViWriteMask(d);
            _parkOp[q] = d.I_BIT ? -1 : d.LowerIndex;
            _parkIs[q] = d.L_IS & 15;
            _parkIt[q] = d.L_IT & 15;
            int imm = (int)(code[q * 2] & 0x7FFu);
            if ((imm & 0x400) != 0) imm -= 0x800;
            _parkTarget[q] = (q + 1 + imm) & PairIndexMask;
            _parkKnown[q] = true;
        }

        private static bool ParkIsBranch(int q) => _parkOp[q] is
            global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B or global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL or
            global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR or global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR or
            global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ or global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE or
            global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGEZ or global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGTZ or
            global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLEZ or global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLTZ;

        // Recomputes ParkCond/ParkRows for pairs [from, to] (their lines read up to 70 pairs on).
        // One backward pass: a pair's line ends at the first event or branch at or after it
        // (q), and what [p, q) touches and which VIs it writes accumulate as p walks down.
        // (Per pair it rescanned its whole line, every fact re-checked against its words:
        // ~25k ParkFacts per full upload, 1.4% of the emulation thread.)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void RefreshParkInfo(int from, int to)
        {
            if (ParkCond == null)
                return;
            const int IBEQ = global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ;
            const int IBNE = global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE;
            const int B = global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B;
            int lo = Math.Max(0, from), hi = Math.Min(PairIndexMask, to);
            if (lo > hi)
                return;
            // Every pair a line from [lo, hi] can read: 64 on and its spin's 5 more; the two
            // before lo for the spin and delay tests.
            int factsHi = Math.Min(PairIndexMask, hi + 70);
            for (int k = Math.Max(0, lo - 2); k <= factsHi; k++)
                ParkFacts(k);
            int q = -1;
            ulong accTouched = 0;
            int accVi = 0;
            for (int p = factsHi; p >= lo; p--)
            {
                bool isEvent = _touchEvent[p];
                bool isBranch = ParkIsBranch(p);
                if (isEvent || isBranch)
                {
                    q = p;
                    accTouched = 0;
                    accVi = 0;
                }
                else
                {
                    accTouched |= _parkTouched[p];
                    accVi |= _parkViWrite[p];
                }
                if (p > hi)
                    continue;

                uint cond = 0;
                ulong all = 0;
                bool delayPair = p > 0 && ParkIsBranch(p - 1);
                // Stopped inside the spin itself, before its test (s) or before its back
                // branch (s + 2): the next test reads the VI values VU0 holds now (nothing in
                // the spin writes them). Not in a delay pair: its branch already decided.
                int spin = -1;
                if (!delayPair && p <= PairIndexMask - 3)
                {
                    if (_parkOp[p] is IBEQ or IBNE)
                        spin = p;
                    else if (_parkOp[p] == B && p >= 2 && _parkTarget[p] == p - 2 && _parkOp[p - 2] is IBEQ or IBNE)
                        spin = p - 2;
                }
                if (spin >= 0)
                {
                    int s = spin;
                    int op = _parkOp[s];
                    int vis = _parkIs[s], vit = _parkIt[s];
                    int viBits = ((1 << vis) | (1 << vit)) & 0xFFFE;
                    bool shape =
                        !_touchEvent[s] && _parkTarget[s] != s &&
                        !ParkIsBranch(s + 1) && !_touchEvent[s + 1] && (_parkViWrite[s + 1] & viBits) == 0 &&
                        _parkOp[s + 2] == B && _parkTarget[s + 2] == s && !_touchEvent[s + 2] &&
                        !ParkIsBranch(s + 3) && !_touchEvent[s + 3] && (_parkViWrite[s + 3] & viBits) == 0;
                    if (shape)
                    {
                        all = _parkTouched[s] | _parkTouched[s + 1] | _parkTouched[s + 2] | _parkTouched[s + 3] |
                              ((ulong)(uint)((1 << vis) | (1 << vit)) << 32);
                        cond = (uint)(op == IBEQ ? 1 : 2) | (uint)(vis << 8) | (uint)(vit << 16);
                    }
                }
                else if (!delayPair && !isEvent && !isBranch && q >= 0 && q - p < 64 && q <= PairIndexMask - 5 &&
                         !_touchEvent[q] && _parkOp[q] is IBEQ or IBNE)
                {
                    // The line from p reaches the conditional VI branch q, with nothing on the
                    // way writing what it tests, and q's fall-through is a spin on the same test.
                    int op = _parkOp[q];
                    int vis = _parkIs[q], vit = _parkIt[q];
                    int viBits = ((1 << vis) | (1 << vit)) & 0xFFFE;
                    int dl = q + 1, s = q + 2;
                    bool shape = (accVi & viBits) == 0 &&
                        !ParkIsBranch(dl) && !_touchEvent[dl] && (_parkViWrite[dl] & viBits) == 0 &&
                        _parkOp[s] == op && _parkIs[s] == vis && _parkIt[s] == vit &&
                        _parkTarget[s] == _parkTarget[q] && !_touchEvent[s] &&
                        !ParkIsBranch(s + 1) && !_touchEvent[s + 1] && (_parkViWrite[s + 1] & viBits) == 0 &&
                        _parkOp[s + 2] == B && _parkTarget[s + 2] == s && !_touchEvent[s + 2] &&
                        !ParkIsBranch(s + 3) && !_touchEvent[s + 3] && (_parkViWrite[s + 3] & viBits) == 0;
                    if (shape)
                    {
                        all = accTouched | _parkTouched[q] | _parkTouched[dl] | _parkTouched[s] |
                              _parkTouched[s + 1] | _parkTouched[s + 2] | _parkTouched[s + 3] |
                              ((ulong)(uint)((1 << vis) | (1 << vit)) << 32);
                        cond = (uint)(op == IBEQ ? 1 : 2) | (uint)(vis << 8) | (uint)(vit << 16);
                    }
                }
                byte* row = ParkRows + p * TouchDistanceStride;
                ulong* row64 = (ulong*)row;
                if (cond == 0)
                {
                    for (int k = 0; k < TouchDistanceStride / 8; k++)
                        row64[k] = 0;
                }
                else
                {
                    for (int r = 0; r < TouchDistanceStride; r++)
                        row[r] = r < 48 && ((all >> r) & 1) == 0 ? (byte)255 : (byte)0;
                }
                ParkCond[p] = cond;
            }
        }

        // VU0.SmartV2_IndexEntry[512], allocated once at initialize, never moved.
        private static VU0.SmartV2_IndexEntry* _smartV2Rows;

        /// <summary>Builds the chain image once. Safe to call repeatedly.</summary>
        public static void Initialize(VU0 vu)
        {
            if (vu == null || Initialized)
                return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;
            if (vu.v0registers == null || vu.runState == null || vu.DataMem == null)
                return;

            _vu = vu;
            _dataPin = GCHandle.Alloc(vu.DataMem, GCHandleType.Pinned);

            // One 16-byte row per pair index, for the life of the process. No row has an
            // entry until the VIF cache publishes a program.
            _smartV2Rows = (VU0.SmartV2_IndexEntry*)NativeMemory.AllocZeroed(
                (nuint)(PairIndexMask + 1), (nuint)sizeof(VU0.SmartV2_IndexEntry));
            for (int i = 0; i <= PairIndexMask; i++)
                _smartV2Rows[i].Owner = -1;
            vu.SmartV2_Table = _smartV2Rows;
            PX86.PS2Emulator.HWController.VIFx86.VuSyncContext.Vu0RowsCell[0] = (long)_smartV2Rows;
            // Near VU0's registers: the EE's macro gate reads a row off that one base register.
            TouchDistance = (byte*)PX86.PS2Emulator.Memory.Vu0NearMemory.Alloc((nuint)((PairIndexMask + 2) * TouchDistanceStride));
            _touchKeep = (byte*)NativeMemory.AllocZeroed((nuint)((PairIndexMask + 1) * TouchDistanceStride));
            _spinRows = (byte*)NativeMemory.AllocZeroed((nuint)(SpinRowCapacity * TouchDistanceStride));
            ParkCond = (uint*)NativeMemory.AllocZeroed((nuint)((PairIndexMask + 1) * 4));
            ParkRows = (byte*)NativeMemory.AllocZeroed((nuint)((PairIndexMask + 1) * TouchDistanceStride));
            for (int p = 0; p <= PairIndexMask; p++)
            {
                _touchNext[p] = -2;
                _touchTarget[p] = -1;
            }

            BuildSmartV2ChainImage();
        }

        // R10 <- SmartEventLimit - R13. VU0 has no transfer in flight, so the next event
        // is the end of the invocation's budget.
        private static void EmitSmartSetEvent(X64Emitter x)
        {
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.MovMem64(Reg.State, St.SmartEventLimit, RAX);
            x.MovReg64Reg64(R10, RAX);
            x.Sub64RegReg(R10, Reg.Cycles);
        }

        // R13 <- now.
        private static void EmitSmartNow(X64Emitter x)
        {
            x.Mov64(Reg.Cycles, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(Reg.Cycles, R10);
        }

        // Address of the EE's CP0 COUNT. What VU0 owes the EE is COUNT minus its own
        // clock, so this is the only EE-side thing the chain has to reach.
        private static long EeSyncCounterAddress()
        {
            PX86.PS2Emulator.EE.EE ee = _vu.Cpu;
            if (ee == null || ee.runState == null)
                return 0;
            return (long)(ee.CPr + 9);
        }

        // What VIF hands VU0's emitted stop (VIFx86Builder fills it): [0] VIF0's register
        // commit, [1] its VuExecuting, [2] its DeferredWaitForVu, [3] the EE's COUNT, [4] 1 once
        // filled, [5] VU0's VPU_STAT.
        internal static readonly long* StopContext = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8, 8);

        // A program's E-bit stop -- VU0.FinishNativeProgram and Vif.NotifyVuMicroStopped(0) --
        // as emitted code, field for field. Managed only until VIF has filled StopContext.
        private static void EmitVu0Stop(X64Emitter x)
        {
            var managed = new List<int>(2);
            x.MovReg64Imm64(R11, (long)StopContext);
            x.CmpMem64Imm8(R11, 4 * 8, 0);
            managed.Add(x.JzRel32Placeholder());

            // FlushMicroPipelines: FlushQPipe, P, the waits, the VI backup, the FMAC pipe.
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int noQ = x.JzRel32Placeholder();
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.CommitQ);
            x.AddRspImm32(8);
            x.PatchRel32(noQ, x.Position);
            x.MovMem32Imm32(Reg.State, St.QBusy, 0);
            x.MovMem32Imm32(Reg.State, St.PBusy, 0);
            x.Mov32(RAX, Reg.Vu, Vu.P);
            x.MovMem32(Reg.State, St.PreviousP, RAX);
            x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
            x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
            x.MovMem32Imm32(Reg.State, St.VIBackupCycles, 0);
            x.MovMem32Imm32(Reg.State, St.VIRegNumber, 0);
            x.MovMem32Imm32(Reg.State, St.VIOldValue, 0);
            x.PxorXmm(0, 0);
            x.MovdquStore(Reg.State, St.FmacPipe, 0);
            // FillFlagPipe(MAC, STATUS).
            x.Mov32(RAX, Reg.Vu, Vu.MAC);
            x.MovMem32(Reg.Vu, Vu.CommittedMac, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.MacPipe, 0);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.MovMem32(Reg.Vu, Vu.CommittedStatus, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.StatusPipe, 0);
            x.Mov32(RAX, Reg.Vu, Vu.CLIP);
            x.MovMem32(Reg.Vu, Vu.CommittedClip, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.ClipPipe, 0);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.MovMem64(Reg.Vu, Vu.CommittedFlagReady, RAX);
            x.MovMem64(Reg.Vu, Vu.CommittedClipReady, RAX);
            x.MovqXmmFromReg64(0, RAX);
            x.Punpcklqdq(0, 0);
            x.MovdquStore(Reg.Vu, Vu.FlagReady, 0);
            x.MovdquStore(Reg.Vu, Vu.FlagReady + 16, 0);
            x.MovdquStore(Reg.Vu, Vu.ClipReady, 0);
            x.MovdquStore(Reg.Vu, Vu.ClipReady + 16, 0);
            x.MovMem32Imm32(Reg.Vu, Vu.NextFlagWrite, 0);
            x.MovMem32Imm32(Reg.Vu, Vu.NextClipWrite, 0);

            // Running is already clear; VPU_STAT's VBS0 drops (interlocked, as managed).
            x.MovReg64Imm64(R11, (long)StopContext);
            x.Mov64(RAX, R11, 5 * 8);
            x.LockAndMem32Imm32(RAX, 0, unchecked((int)~0x1u));
            // NotifyVuMicroStopped(0): VIF0's gate opens, its registers commit, Count levels.
            x.Mov64(RAX, R11, 1 * 8);
            x.MovMem32Imm32(RAX, 0, 0);
            x.Mov64(RAX, R11, 2 * 8);
            x.MovMem32Imm32(RAX, 0, 0);
            x.Mov64(RAX, R11, 0);
            x.SubRspImm32(8);
            x.CallReg(RAX);
            x.AddRspImm32(8);
            x.MovReg64Imm64(R11, (long)StopContext);
            x.Mov64(RAX, R11, 3 * 8);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(Reg.State, St.Count, RAX);

            x.MovMem32Imm32(Reg.State, St.EndsAfterPair, 0);
            x.MovMem32Imm32(Reg.State, St.TBitPending, 0);
            x.MovMem32Imm32(Reg.State, St.DBitPending, 0);
            // A branch in flight at the stop lands: Position = BranchTarget.
            x.CmpMem32Imm8(Reg.State, St.BranchPending, 0);
            int noBranch = x.JzRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.BranchTarget);
            x.Shr32Imm(RAX, 2);
            x.MovMem32(Reg.Vu, Vu.Position, RAX);
            x.PatchRel32(noBranch, x.Position);
            x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
            x.MovMem32Imm32(Reg.State, St.BranchTarget, 0);
            x.MovMem32Imm32(Reg.State, St.DelayBranchPending, 0);
            x.MovMem32Imm32(Reg.State, St.DelayBranchTarget, 0);
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotTarget, 0);
            int done = x.JmpRel32Placeholder();

            foreach (int j in managed) x.PatchRel32(j, x.Position);
            EmitCallRoutine(x, Routine.ManagedFinish);
            x.PatchRel32(done, x.Position);
        }

        private static void BuildSmartV2ChainImage()
        {
            X64Emitter x = AcquireCompileEmitter();

            // Re-applies queued EE write RCX (its index): the value back into its VF or VI,
            // PendingNext past it. Clobbers RAX, RCX, RDX, R8, XMM0.
            void EmitApplyPendingWrite(X64Emitter e)
            {
                e.MovReg32Reg32(R8, RCX);
                e.Shl32Imm(R8, 5);
                e.Add64RegReg(R8, Reg.State);
                e.Add32Imm(RCX, 1);
                e.MovMem32(Reg.State, St.PendingNext, RCX);
                e.Mov32(RAX, R8, St.PendingEntries + 4);
                e.Cmp32Imm(RAX, 32);
                int applyVi = e.JaeRel32Placeholder();
                // A VF the EE wrote may be out of range: fast copies verify it first.
                e.MovReg32Reg32(RCX, RAX);
                e.MovReg32Imm32(RDX, 1);
                e.Shl32Cl(RDX);
                e.Or32MemReg(Reg.State, St.SmartVfMaybeRaw, RDX);
                e.Shl32Imm(RAX, 4);
                e.Add64RegReg(RAX, Reg.Vu);
                e.MovdquLoad(0, R8, St.PendingEntries + 16);
                e.MovdquStore(RAX, Vu.VF, 0);
                int applied = e.JmpRel32Placeholder();
                e.PatchRel32(applyVi, e.Position);
                e.Sub32Imm(RAX, 32);
                e.Add32RegReg(RAX, RAX);
                e.Add64RegReg(RAX, Reg.Vu);
                e.Movzx32FromMem16(RDX, R8, St.PendingEntries + 16);
                e.MovMem16FromReg16(RAX, Vu.VI, RDX);
                e.PatchRel32(applied, e.Position);
            }

            // ===================== entrances =====================
            // SyncX86 owns its running/re-entrancy gate and derives the EE->VU debt, then
            // joins the shared prologue.
            int syncEntry = x.Position;
            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.CmpMem32Imm8(R11, St.Running, 0);
            int syncIdle = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R11, St.InRun, 0);
            int syncBusy = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, 0); int syncEeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            // Nothing owed: a run would go through the whole prologue only to find its
            // budget spent at dispatch. Leave exactly what that run leaves -- budget
            // expired, nothing retired, TPC at the PC -- and return without entering.
            // (Everything else it writes is the run's own clock, rebuilt on every entry.)
            x.Cmp32Imm(RCX, 0);
            int syncOwes = x.JnzRel32Placeholder();
            // Queued EE writes are still to be put in place by a run.
            x.CmpMem32Imm8(R11, St.PendingWrites, 0);
            int syncQueued = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R11, St.ExitReason, (int)ExitReason.BudgetExpired);
            x.MovMem32Imm32(R11, St.CyclesRan, 0);
            x.MovMem32Imm32(R11, St.CycleLimit, 0);
            x.MovReg64Imm64(RDX, (long)_vu.v0registers);
            x.Mov32(RAX, RDX, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(RDX, Vu.TPC, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
            x.PatchRel32(syncOwes, x.Position);
            x.PatchRel32(syncQueued, x.Position);
            int syncBudgetReady = x.JmpRel32Placeholder();

            int runEntry = x.Position;
            x.MovReg64Imm64(RAX, 0); int eeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);

            // RCX is an unsigned budget from here on: RunX86Pairs, and FinishX86/WaitX86,
            // which have to run past the EE's COUNT because the EE is stalled on the
            // macro that called them, enter here directly.
            int budgetEntry = x.Position;
            x.PatchRel32(syncBudgetReady, budgetEntry);

            EmitPrologue(x);

            // Host FP environment is restored at exit. 0xFFC0 is exceptions masked, RC =
            // toward zero, and DAZ + FTZ. LDMXCSR only when it is not already the VU's.
            // The EE thread's MXCSR is known (JITx86.EeThreadMxcsr, kept by every chain that
            // changes it): STMXCSR stalls ~15 cycles and its result was read back at once.
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(X64Reg.RSP, Reg.MxcsrSaved, RAX);
            // Only the control bits decide: the saved word also carries the sticky
            // exception-status flags (precision is set by nearly every float op), which made
            // this test fail on every entry and every exit paid two serializing LDMXCSRs.
            // EAX still holds the word just saved.
            x.And32Imm(RAX, 0xFFC0);
            x.Cmp32Imm(RAX, 0xFFC0);
            int mxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, Reg.MxcsrChain, unchecked((int)0xFFC0));
            EmitMxcsr(x, true, Reg.MxcsrChain);
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32Imm32(RAX, 0, unchecked((int)0xFFC0));
            x.PatchRel32(mxcsrAlreadySet, x.Position);

            x.MovReg32Reg32(Reg.Limit, RCX);              // invocation budget for now
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v0registers);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState);
            // Parked only until the next run: a spin it stays in parks again at its back edge.
            x.MovMem64Imm32(Reg.State, St.SmartGateRow, 0);

            // XMM6 is the host's: it goes to the frame. ACC comes from memory on every way
            // in -- the EE may have run since the last run left. VU0 caches no VF register
            // (the builder), so XMM7-XMM15 are never touched and never saved.
            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);   // unsigned invocation budget
            x.Add32RegReg(Reg.Limit, Reg.Cycles);              // transient wrapping COUNT target
            x.MovReg64Imm64(Reg.Data, _dataPin.AddrOfPinnedObject().ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            // A run is not re-entrant: managed code a terminal calls can ask VU0 to sync,
            // and that lands back here with nothing to retire.
            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);

            // ---- EE writes queued since the last run (RuntimeState.PendingWrites) ----
            // The registers go back to what VU0 held before them, newest first (a register
            // written twice ends at its oldest value); each entry keeps the value the EE put
            // there. The invocation's own target is kept, and this run becomes the first
            // segment: up to the first write's time. The exit re-applies each write at the
            // end of its segment and re-enters for the next.
            int noPending;
            int segmentSetup;
            {
                x.CmpMem32Imm8(Reg.State, St.PendingWrites, 0);
                noPending = x.JzRel32Placeholder();
                x.CmpMem32Imm8(Reg.State, St.PendingRelative, 0);
                int absolute = x.JzRel32Placeholder();
                x.MovMem32(Reg.State, St.PendingTarget, RCX);        // a budget from the last segment
                int targetKept = x.JmpRel32Placeholder();
                x.PatchRel32(absolute, x.Position);
                x.MovReg32Reg32(RAX, RCX);
                x.Add32RegReg(RAX, Reg.Cycles);
                x.MovMem32(Reg.State, St.PendingTarget, RAX);        // a COUNT to reach
                x.PatchRel32(targetKept, x.Position);
                x.MovMem32Imm32(Reg.State, St.PendingNext, 0);
                x.MovMem32Imm32(Reg.State, St.PendingRan, 0);
                x.Mov32(R9, Reg.State, St.PendingWrites);
                int rewind = x.Position;
                x.Sub32Imm(R9, 1);
                x.MovReg32Reg32(R8, R9);
                x.Shl32Imm(R8, 5);
                x.Add64RegReg(R8, Reg.State);
                x.Mov32(RAX, R8, St.PendingEntries + 4);
                x.Cmp32Imm(RAX, 32);
                int rewindVi = x.JaeRel32Placeholder();
                x.Shl32Imm(RAX, 4);
                x.Add64RegReg(RAX, Reg.Vu);
                x.MovdquLoad(0, RAX, Vu.VF);
                x.MovdquLoad(1, R8, St.PendingEntries + 16);
                x.MovdquStore(RAX, Vu.VF, 1);
                x.MovdquStore(R8, St.PendingEntries + 16, 0);
                int rewound = x.JmpRel32Placeholder();
                x.PatchRel32(rewindVi, x.Position);
                x.Sub32Imm(RAX, 32);
                x.Add32RegReg(RAX, RAX);
                x.Add64RegReg(RAX, Reg.Vu);
                x.Movzx32FromMem16(RDX, RAX, Vu.VI);
                x.Movzx32FromMem16(R11, R8, St.PendingEntries + 16);
                x.MovMem16FromReg16(RAX, Vu.VI, R11);
                x.MovMem32(R8, St.PendingEntries + 16, RDX);
                x.PatchRel32(rewound, x.Position);
                x.Cmp32Imm(R9, 0);
                x.PatchRel32(x.JnzRel32Placeholder(), rewind);
                x.Mov32(RCX, Reg.State, St.PendingEntries);
                x.Sub32RegReg(RCX, Reg.Cycles);
                x.MovReg32Imm32(RDX, 0);
                x.Cmp32Imm(RCX, 0);
                x.Cmovl32RegReg(RCX, RDX);
                // A segment's budget (RCX): what the entry set from the invocation's.
                segmentSetup = x.Position;
                x.MovMem32(Reg.State, St.CycleLimit, RCX);
                x.MovReg32Reg32(Reg.Limit, RCX);
                x.Add32RegReg(Reg.Limit, Reg.Cycles);
            }
            x.PatchRel32(noPending, x.Position);

            // ---- the run's clock ----
            // CycleLimit is the unsigned invocation budget. SmartLimit is the run's 64-bit
            // unwrapped deadline; flagCycle, the Q/P age and the VI backup window become
            // absolute cycles on it, so nothing per pair has to count them.
            // CycleLimit (the unsigned budget) + now, unwrapped: the budget is still in
            // RCX (Reg.Limit took a copy of it and was advanced by now).
            x.MovReg32Reg32(RAX, RCX);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Sub64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartFlagDelta, RAX);
            x.MovMem64(Reg.State, St.SmartAgeCycle, Reg.Cycles);
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartViExpire, RAX);

            // ===================== dispatch =====================
            // R13 is "now" on every way in.
            int dispatch = x.Position;
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.Cmp64RegReg(Reg.Cycles, RAX);
            // RAX = SmartLimit from here to the event set below (nothing between writes it).
            int noBudget = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int notRunning = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int stalled = x.JnzRel32Placeholder();

            // InterpVU0::Execute clears the M-bit park every time execution actually
            // resumes -- after the gates, so a call which executes nothing keeps it.
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 0);
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);
            // EmitSmartSetEvent with SmartLimit already in RAX.
            x.MovMem64(Reg.State, St.SmartEventLimit, RAX);
            x.MovReg64Reg64(R10, RAX);
            x.Sub64RegReg(R10, Reg.Cycles);

            // Where the last run left off, exactly -- the live gate of that pair.
            x.Mov64(RAX, Reg.State, St.SmartResume);
            x.Test64RegReg(RAX, RAX);
            int noResume = x.JzRel32Placeholder();
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);
            x.PatchRel32(noResume, x.Position);

            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);

            // Not resuming: the pair's entry, straight off the unit's row table (16-byte
            // rows, Entry at +0). The table never moves, so its address is baked in.
            x.MovReg64Imm64(R11, (long)_smartV2Rows);
            x.MovReg64Reg64(R8, RAX);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R11, R8);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11);
            int notCompiled = x.JzRel32Placeholder();
            x.JmpReg(R11);

            // No published program can be entered at this pair: the cache resolves it
            // once, then dispatch again. Zero back means nothing in micro memory could
            // give it an entry and the program stops, as an unpublished slot does.
            x.PatchRel32(notCompiled, x.Position);
            x.MovReg64Imm64(R11, (long)(delegate* unmanaged[Cdecl]<int>)&NativeSmartV2Compile);
            x.CallReg(R11);
            x.Cmp32Imm(RAX, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);

            // ===================== terminal blocks =====================
            // E bit retired: the program is over. Running is cleared before the stop, which
            // flushes the pipes, notifies VIF and levels Count with the EE (EmitVu0Stop).
            int stopBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitVu0Stop(x);
            int stopToExit = x.JmpRel32Placeholder();

            // T or D bit armed by FBRST: the pair has executed and the program stops.
            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            int interruptToExit = x.JmpRel32Placeholder();

            // ===================== exit =====================
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stalled, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            x.PatchRel32(notRunning, exitBlock);
            // Park prediction for the pair the run stopped before: the spin it reaches
            // parks it on the VI values it holds now (ParkCond) -> publish that pair's row.
            {
                x.MovMem64Imm32(Reg.State, St.ParkRow, 0);
                x.CmpMem32Imm8(Reg.State, St.Running, 0);
                List<int> noPark = new List<int>(4);
                noPark.Add(x.JzRel32Placeholder());
                // A segment with queued writes still to re-apply: nothing reads a prediction
                // before the invocation's last segment makes its own.
                x.Mov32(RAX, Reg.State, St.PendingNext);
                x.Cmp32(RAX, Reg.State, St.PendingWrites);
                noPark.Add(x.JlRel32Placeholder());
                // A branch inside the VI backup window may read an old value, not the VI.
                x.CmpMem32Imm8(Reg.State, St.VIBackupCycles, 0);
                noPark.Add(x.JnzRel32Placeholder());
                x.Mov32(RDX, Reg.Vu, Vu.Position);
                x.MovReg32Reg32(R11, RDX);
                x.Shr32Imm(RDX, 1);
                x.And32Imm(RDX, PairIndexMask);
                x.MovReg64Imm64(R8, (long)ParkCond);
                x.Mov32BaseIndexScale4(R8, R8, RDX);
                x.Test64RegReg(R8, R8);
                noPark.Add(x.JzRel32Placeholder());
                x.MovReg64Reg64(R9, Reg.Vu);
                x.Add64Imm(R9, Vu.VI);
                x.MovReg32Reg32(RAX, R8);
                x.Shr32Imm(RAX, 8);
                x.And32Imm(RAX, 15);
                x.Add32RegReg(RAX, RAX);
                x.Movzx32FromMem16BaseIndex(RAX, R9, RAX);
                x.MovReg32Reg32(RCX, R8);
                x.Shr32Imm(RCX, 16);
                x.And32Imm(RCX, 15);
                x.Add32RegReg(RCX, RCX);
                x.Movzx32FromMem16BaseIndex(RCX, R9, RCX);
                x.Cmp32RegReg(RAX, RCX);
                int equal = x.JzRel32Placeholder();
                x.Test32Imm(R8, 1);                       // IBEQ: unequal values stay
                noPark.Add(x.JzRel32Placeholder());
                int stays = x.JmpRel32Placeholder();
                x.PatchRel32(equal, x.Position);
                x.Test32Imm(R8, 2);                       // IBNE: equal values stay
                noPark.Add(x.JzRel32Placeholder());
                x.PatchRel32(stays, x.Position);
                x.MovReg64Imm64(R8, (long)ParkRows);
                x.Shl32Imm(RDX, 6);
                x.Add64RegReg(R8, RDX);
                x.MovMem64(Reg.State, St.ParkRow, R8);
                x.MovMem32(Reg.State, St.ParkPos, R11);
                foreach (int n in noPark)
                    x.PatchRel32(n, x.Position);
            }
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);

            // Count is the VU0 time actually reached while the program still runs (a
            // budget, an M-bit park or a stall leaves the unspent debt for the next run).
            // A stopped program was already levelled to the EE's COUNT by the managed stop.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int stoppedClockAlreadySettled = x.JzRel32Placeholder();
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(stoppedClockAlreadySettled, x.Position);

            // What actually retired: Cycles minus where this run started.
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);

            // Queued EE writes: the one whose time this segment ran to goes back in, and the
            // run goes on to the next one's time (the invocation's own target after the last).
            // A program that stopped takes the rest as an idle VU0 takes writes.
            {
                x.CmpMem32Imm8(Reg.State, St.PendingWrites, 0);
                int noQueue = x.JzRel32Placeholder();
                x.Add32MemReg(Reg.State, St.PendingRan, RAX);
                int applyNext = x.Position;
                x.Mov32(RCX, Reg.State, St.PendingNext);
                x.Cmp32(RCX, Reg.State, St.PendingWrites);
                int allApplied = x.JgeRel32Placeholder();
                EmitApplyPendingWrite(x);
                // The next segment's budget.
                x.Mov32(RCX, Reg.State, St.PendingNext);
                x.Cmp32(RCX, Reg.State, St.PendingWrites);
                int toFinal = x.JgeRel32Placeholder();
                x.MovReg32Reg32(R8, RCX);
                x.Shl32Imm(R8, 5);
                x.Add64RegReg(R8, Reg.State);
                x.Mov32(RCX, R8, St.PendingEntries);
                x.Sub32(RCX, Reg.State, St.Count);
                int haveBudget = x.JmpRel32Placeholder();
                x.PatchRel32(toFinal, x.Position);
                x.Mov32(RCX, Reg.State, St.PendingTarget);
                x.CmpMem32Imm8(Reg.State, St.PendingRelative, 0);
                int relative = x.JnzRel32Placeholder();
                x.Sub32(RCX, Reg.State, St.Count);
                x.PatchRel32(haveBudget, x.Position);
                x.MovReg32Imm32(RDX, 0);
                x.Cmp32Imm(RCX, 0);
                x.Cmovl32RegReg(RCX, RDX);
                x.PatchRel32(relative, x.Position);
                x.CmpMem32Imm8(Reg.State, St.Running, 0);
                x.PatchRel32(x.JzRel32Placeholder(), applyNext);
                // Into the next segment, as a fresh invocation enters (ACC is still XMM6).
                x.MovMem64Imm32(Reg.State, St.SmartGateRow, 0);
                x.Mov32(Reg.Cycles, Reg.State, St.Count);
                x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
                x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);
                x.MovMem32Imm32(Reg.State, St.InRun, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), segmentSetup);
                x.PatchRel32(allApplied, x.Position);
                x.Mov32(RAX, Reg.State, St.PendingRan);
                x.MovMem32(Reg.State, St.CyclesRan, RAX);
                x.MovMem32Imm32(Reg.State, St.PendingWrites, 0);
                x.MovMem32Imm32(Reg.State, St.PendingNext, 0);
                x.PatchRel32(noQueue, x.Position);
            }

            // Shared teardown. The re-entry path joins here with EAX already zero.
            int teardown = x.Position;
            x.Mov32(RDX, X64Reg.RSP, Reg.MxcsrSaved);
            x.And32Imm(RDX, 0xFFC0);
            x.Cmp32Imm(RDX, 0xFFC0);
            int mxcsrUnchanged = x.JzRel32Placeholder();
            EmitMxcsr(x, true, Reg.MxcsrSaved);
            x.Mov32(RDX, X64Reg.RSP, Reg.MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
            x.PatchRel32(mxcsrUnchanged, x.Position);
            x.MovdquLoad(Reg.AccXmm, X64Reg.RSP, Reg.SavedAccXmm);
            x.AddRspImm32(Reg.FrameBytes);
            for (int i = Reg.Preserved.Length - 1; i >= 0; i--)
                x.Pop(Reg.Preserved[i]);
            x.Ret();

            // A sync asked for from inside a run: nothing to do, nothing retired.
            x.PatchRel32(reentered, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), teardown);

            int syncIdleReturn = x.Position;
            x.PatchRel32(syncIdle, syncIdleReturn);
            x.PatchRel32(syncBusy, syncIdleReturn);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            // ===================== smartV2 routines =====================

            // SmartEvent -- jumped to when R10 reaches zero. RAX = where a later run
            // resumes (through the reload), RDX = where this run carries on directly with
            // its registers intact, or 0 to carry on through the reload as well -- which
            // then needs the registers flushed first. VU0's only event is the end of the
            // budget, so a run that is spent leaves here.
            int smartEvent = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            EmitSmartNow(x);
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int eventBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);

            // SmartMBit -- an M-bit pair retired, RAX = where the next run resumes. The
            // program parks: Running stays set, the EE's macro gate reads mBitBreak and
            // decides whether to let it continue.
            int smartMBit = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            EmitSmartNow(x);
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 1);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.MBitBreak);

            // Shared leave: the resume pointer stays for the next run.
            int leave = x.Position;
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.JmpReg(Reg.Exit);

            // The budget is spent at a queued EE write's time (RuntimeState.PendingWrites):
            // brought up to now as a leaving run is, the write goes back in and the run goes
            // on through dispatch -- what a fresh invocation would do from here, without the
            // way out and back in. Its run clocks (age, VI window, flag delta) are the ones
            // materialize just published, so nothing needs rebuilding.
            x.PatchRel32(eventBudgetSpent, x.Position);
            x.Mov32(RCX, Reg.State, St.PendingNext);
            x.Cmp32(RCX, Reg.State, St.PendingWrites);
            x.PatchRel32(x.JgeRel32Placeholder(), leave);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.Mov32(RCX, Reg.State, St.PendingNext);
            EmitApplyPendingWrite(x);
            // What the way out and back in leaves: the exit's TPC, clock and cleared
            // predictions, the entry's unpark and rebased run clocks.
            x.MovMem64Imm32(Reg.State, St.ParkRow, 0);
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.MovMem64Imm32(Reg.State, St.SmartGateRow, 0);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Sub64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartFlagDelta, RAX);
            x.MovMem64(Reg.State, St.SmartAgeCycle, Reg.Cycles);
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartViExpire, RAX);
            // The next limit: the next write's time, else the invocation's own target.
            x.Mov32(RCX, Reg.State, St.PendingNext);
            x.Cmp32(RCX, Reg.State, St.PendingWrites);
            int inRunFinal = x.JgeRel32Placeholder();
            x.MovReg32Reg32(R8, RCX);
            x.Shl32Imm(R8, 5);
            x.Add64RegReg(R8, Reg.State);
            x.Mov32(RAX, R8, St.PendingEntries);
            int inRunAbsolute = x.JmpRel32Placeholder();
            x.PatchRel32(inRunFinal, x.Position);
            x.Mov32(RAX, Reg.State, St.PendingTarget);
            x.CmpMem32Imm8(Reg.State, St.PendingRelative, 0);
            int inRunRelative = x.JnzRel32Placeholder();
            x.PatchRel32(inRunAbsolute, x.Position);
            // A COUNT: its distance from now (the run's clock is COUNT, unwrapped from the
            // 32-bit start), none when already reached.
            x.MovReg32Reg32(RCX, Reg.Cycles);
            x.Sub32RegReg(RAX, RCX);
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RAX, 0);
            x.Cmovl32RegReg(RAX, RDX);
            x.PatchRel32(inRunRelative, x.Position);
            x.MovReg32Reg32(RAX, RAX);                    // zero-extend the distance
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            // SmartToDispatch -- a jump whose destination only dispatch can resolve (a
            // computed target, or a pair outside this image). Position is set. Dispatch
            // can leave the run from here, so everything is brought up to now first --
            // all of it is idempotent if the run carries on instead.
            int smartToDispatch = x.Position;
            EmitSmartNow(x);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            // SmartMaterialize -- R13 = now. Everything outside the run reads the pipeline
            // countdowns, flagCycle, ACC and the VF registers from memory, so they are
            // brought up to now before anything else looks.
            int smartMaterialize = x.Position;
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Or32(RAX, Reg.State, St.PBusy);
            int materializePipesIdle = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, Reg.Cycles);
            EmitCallRoutine(x, SmartAgeSlot);
            x.PatchRel32(materializePipesIdle, x.Position);
            // VIBackupCycles = max(0, SmartViExpire - now), compared before subtracting so
            // an expired window cannot underflow into a huge positive distance.
            x.Mov64(RAX, Reg.State, St.SmartViExpire);
            x.Cmp64RegReg(RAX, Reg.Cycles);
            int viExpired = x.JbeRel32Placeholder();
            x.Sub64RegReg(RAX, Reg.Cycles);
            int viDone = x.JmpRel32Placeholder();
            x.PatchRel32(viExpired, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(viDone, x.Position);
            x.MovMem32(Reg.State, St.VIBackupCycles, RAX);
            x.Mov64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
            x.Ret();

            // SmartAge -- RCX = the cycle to bring Q and P up to. A Q result whose
            // countdown finishes inside the gap is published exactly as the per-cycle
            // routine publishes it.
            int smartAge = x.Position;
            x.Cmp64(RCX, Reg.State, St.SmartAgeCycle);
            int ageNothing = x.JbeRel32Placeholder();
            x.MovReg64Reg64(RAX, RCX);
            x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
            x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
            x.Cmp64Imm(RAX, 0x7FFFFFFF);
            int ageFits = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RAX, 0x7FFFFFFF);
            x.PatchRel32(ageFits, x.Position);

            x.Mov32(RDX, Reg.State, St.QBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoQ = x.JleRel32Placeholder();
            x.Cmp32RegReg(RDX, RAX);
            int ageQStill = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.QBusy, 0);
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int ageNoPending = x.JzRel32Placeholder();
            // CommitQ, inline: RAX (the age) stays live, so RDX (dead: QBusy is written)
            // and RCX (CommitQ's own scratch) carry it.
            x.Mov32(RDX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RDX);
            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RDX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RDX, 0xFCF);
            x.Or32RegReg(RDX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RDX);
            for (int k = 0; k < 4; k++)
            {
                x.Mov32(RDX, Reg.Vu, Vu.StatusPipe + 4 * k);
                x.And32Imm(RDX, 0xFCF);
                x.Or32RegReg(RDX, RCX);
                x.MovMem32(Reg.Vu, Vu.StatusPipe + 4 * k, RDX);
            }
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
            x.PatchRel32(ageNoPending, x.Position);
            int ageQDone = x.JmpRel32Placeholder();
            x.PatchRel32(ageQStill, x.Position);
            x.Sub32RegReg(RDX, RAX);
            x.MovMem32(Reg.State, St.QBusy, RDX);
            x.PatchRel32(ageNoQ, x.Position);
            x.PatchRel32(ageQDone, x.Position);

            x.Mov32(RDX, Reg.State, St.PBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoP = x.JleRel32Placeholder();
            x.Sub32RegReg(RDX, RAX);
            int agePStill = x.JgRel32Placeholder();
            x.Xor32RegReg(RDX, RDX);
            x.PatchRel32(agePStill, x.Position);
            x.MovMem32(Reg.State, St.PBusy, RDX);
            x.PatchRel32(ageNoP, x.Position);

            x.PatchRel32(ageNothing, x.Position);
            x.Ret();

            // SmartWaitQ / SmartWaitP -- RCX = the cycle at which this pair would reach
            // its Q/P interlock. RDX is the maximum additional wait which can be paid
            // before SmartLimit, or -1 for an unchecked caller. Probe first: a wait larger
            // than RDX returns -1 WITHOUT aging anything, so the pair is left unissued and
            // retried by the next run. On success, age once to (now + wait), RAX = wait.
            int smartWaitQ = -1, smartWaitP = -1;
            for (int pipe = 0; pipe < 2; pipe++)
            {
                int busy = pipe == 0 ? St.QBusy : St.PBusy;
                if (pipe == 0) smartWaitQ = x.Position; else smartWaitP = x.Position;
                x.Mov32(RAX, Reg.State, busy);
                x.Cmp32Imm(RAX, 0);
                int waitNoBusy = x.JleRel32Placeholder();

                // R8 = elapsed since Q/P were last materialized: the countdown as it would
                // look at RCX, without mutating runtime state yet.
                x.MovReg64Reg64(R8, RCX);
                x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
                int waitNoElapsed = x.JbeRel32Placeholder();
                x.Sub64(R8, Reg.State, St.SmartAgeCycle);
                x.Cmp64Imm(R8, 0x7FFFFFFF);
                int waitElapsedFits = x.JbeRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);          // any live countdown is <= int.MaxValue
                int waitHaveEffective = x.JmpRel32Placeholder();
                x.PatchRel32(waitElapsedFits, x.Position);
                x.Cmp32RegReg(RAX, R8);
                int waitStillBusy = x.JgRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                int waitAfterSubtract = x.JmpRel32Placeholder();
                x.PatchRel32(waitStillBusy, x.Position);
                x.Sub32RegReg(RAX, R8);
                x.PatchRel32(waitAfterSubtract, x.Position);
                x.PatchRel32(waitNoElapsed, x.Position);
                x.PatchRel32(waitHaveEffective, x.Position);

                x.Cmp64Imm(RDX, -1);
                int waitUnlimited = x.JeRel32Placeholder();
                x.Cmp64RegReg(RAX, RDX);
                int waitDenied = x.JaRel32Placeholder();
                x.PatchRel32(waitUnlimited, x.Position);
                x.Add64RegReg(RCX, RAX);
                x.Push(RAX);
                EmitCallRoutine(x, SmartAgeSlot);
                x.Pop(RAX);
                x.Ret();

                x.PatchRel32(waitNoBusy, x.Position);
                x.Xor32RegReg(RAX, RAX);
                x.Push(RAX);
                EmitCallRoutine(x, SmartAgeSlot); // still age the OTHER pipe to RCX
                x.Pop(RAX);
                x.Ret();

                x.PatchRel32(waitDenied, x.Position);
                x.MovReg64Imm64(RAX, -1);
                x.Ret();
            }

            // CommitQ -- publish a finished FDIV result into Q and fold its I/D bits into
            // STATUS and all four STATUS instances.
            int commitQ = x.Position;
            x.Mov32(RAX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RAX);
            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, 0xFCF);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);
            // Each STATUS instance on its own: the pairs write them as single dwords, which a
            // 16-byte load across them would wait on instead of forwarding from. One load and
            // one store each (two read-modify-writes of a dword chain through forwarding).
            for (int k = 0; k < 4; k++)
            {
                x.Mov32(RAX, Reg.Vu, Vu.StatusPipe + 4 * k);
                x.And32Imm(RAX, 0xFCF);
                x.Or32RegReg(RAX, RCX);
                x.MovMem32(Reg.Vu, Vu.StatusPipe + 4 * k, RAX);
            }
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
            x.Ret();

            // FinishX86 / WaitX86 -- what the EE's macro gate calls: one bounded slice
            // towards the end of the program (Wait also stops at the M-bit park). VU0
            // microcode may legitimately poll state which changes outside this call, so an
            // unbounded native loop would turn a guest wait into a host deadlock: EAX = 1
            // tells the gate to yield and retry the macro next tick. Windows ABI: the
            // 40-byte frame realigns X64Reg.RSP and is the callee's home area.
            int finishEntry = -1, waitEntry = -1;
            Span<int> finishTargetImm = stackalloc int[2];
            for (int variant = 0; variant < 2; variant++)
            {
                bool stopOnMBit = variant == 1;
                if (stopOnMBit) waitEntry = x.Position; else finishEntry = x.Position;
                x.SubRspImm32(40);

                x.MovReg64Imm64(R11, (long)_vu.runState);
                x.CmpMem32Imm8(R11, St.Running, 0);
                int done = x.JzRel32Placeholder();

                x.Mov32(RAX, R11, St.Count);
                x.MovMem32(X64Reg.RSP, 32, RAX);
                int alreadyParked = -1;
                if (stopOnMBit)
                {
                    x.MovReg64Imm64(R11, (long)_vu.v0registers);
                    x.Xor32RegReg(RAX, RAX);
                    x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                    alreadyParked = x.JnzRel32Placeholder();
                }

                x.MovReg32Imm32(RCX, 2048);
                x.MovReg64Imm64(RAX, (long)_vu.runState);
                x.MovMem32Imm32(RAX, St.PendingRelative, 1);
                x.MovReg64Imm64(R11, 0); finishTargetImm[variant] = x.Position - 8;
                x.CallReg(R11);
                x.MovReg64Imm64(R11, (long)_vu.runState);
                x.MovMem32Imm32(R11, St.PendingRelative, 0);

                if (alreadyParked >= 0)
                    x.PatchRel32(alreadyParked, x.Position);
                // EAX is elapsed VU time. The stop callback may have rebased Count, so
                // derive the reached clock from the saved start, not that field.
                x.Add32(RAX, X64Reg.RSP, 32);
                x.MovReg64Imm64(RDX, EeSyncCounterAddress());
                x.Mov32(RCX, RDX, 0);
                x.MovReg32Reg32(R8, RAX);
                x.Sub32RegReg(R8, RCX);
                x.Cmp32Imm(R8, 0);
                int eeAlreadyCaughtUp = x.JleRel32Placeholder();
                x.MovMem32(RDX, 0, RAX);
                x.MovReg32Reg32(RCX, RAX);
                x.PatchRel32(eeAlreadyCaughtUp, x.Position);

                x.MovReg64Imm64(R11, (long)_vu.runState);
                x.CmpMem32Imm8(R11, St.Running, 0);
                int stillRunning = x.JnzRel32Placeholder();
                x.MovMem32(R11, St.Count, RCX);
                int stopped = x.JmpRel32Placeholder();
                x.PatchRel32(stillRunning, x.Position);

                int parked = -1;
                if (stopOnMBit)
                {
                    x.MovReg64Imm64(R11, (long)_vu.v0registers);
                    x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                    parked = x.JnzRel32Placeholder();
                }

                x.MovReg32Imm32(RAX, 1);
                int returnResult = x.JmpRel32Placeholder();

                int success = x.Position;
                x.PatchRel32(done, success);
                x.PatchRel32(stopped, success);
                if (parked >= 0)
                    x.PatchRel32(parked, success);
                x.Xor32RegReg(RAX, RAX);

                x.PatchRel32(returnResult, x.Position);
                x.AddRspImm32(40);
                x.Ret();
            }

            // SmartVerifyRaw -- ECX = the VF registers the fast copy about to be entered
            // assumes in range. Of those SmartVfMaybeRaw holds, every one that is in range
            // after all (no lane with exponent 255) loses its bit; EAX = the ones left, 0
            // when the fast copy may be entered. Cold: only an outside write it overlaps.
            int verifyRaw = x.Position;
            {
                x.Mov32(R11, Reg.State, St.SmartVfMaybeRaw);
                x.MovReg32Reg32(RAX, R11);
                x.And32RegReg(RAX, RCX);
                int none = x.JzRel32Placeholder();
                x.MovReg32Reg32(RDX, RAX);
                x.Shr32Imm(RDX, 1);                       // VF00 is never in the mask
                x.MovReg32Imm32(R8, 16);
                x.MovReg32Imm32(R9, 2);
                x.MovdquLoad(1, Reg.Routines, SmartV2ConstAlign);   // 0x7F800000 per lane
                int top = x.Position;
                x.Test32Imm(RDX, 1);
                int notThis = x.JzRel32Placeholder();
                x.MovdquLoadBaseIndexDisp(0, Reg.Vu, R8, Vu.VF);
                x.PandXmm(0, 1);
                x.Pcmpeqd(0, 1);
                x.Movmskps(RCX, 0);
                x.Test64RegReg(RCX, RCX);
                int outOfRange = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, R9);
                x.Not32(RCX);
                x.And32RegReg(R11, RCX);
                x.And32RegReg(RAX, RCX);
                x.PatchRel32(outOfRange, x.Position);
                x.PatchRel32(notThis, x.Position);
                x.Add32Imm(R8, 16);
                x.Add32RegReg(R9, R9);
                x.Shr32Imm(RDX, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), top);
                x.MovMem32(Reg.State, St.SmartVfMaybeRaw, R11);
                x.PatchRel32(none, x.Position);
                x.Ret();
            }

            // ===================== routine table =====================
            while ((x.Position & 15) != 0) x.Code.Add(0xCC);
            int table = x.Position;
            for (int slot = 0; slot < Routine.Slots; slot += 8) x.Code.AddI64(0);
            for (int pad = Routine.Slots; pad < Routine.ConstBlock; pad += 8) x.Code.AddI64(0);

            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F7FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xFF7FFFFFu));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x00800000);
            for (int slot = 0; slot < SmartTableQwords; slot++) x.Code.AddI64(0);

            // CLIP interleave: index = (lanes over +|W|) | (lanes under -|W|) << 3, value =
            // the six CLIP bits +x -x +y -y +z -z.
            for (int index = 0; index < 64; index++)
            {
                int over = index & 7;
                int under = index >> 3;
                int bits = 0;
                for (int lane = 0; lane < 3; lane++)
                    bits |= (((over >> lane) & 1) << (lane * 2)) | (((under >> lane) & 1) << (lane * 2 + 1));
                x.Code.Add((byte)bits);
            }
            {
                ReadOnlySpan<uint> broadcast =
                [
                    0x41800000u, 0x45800000u, 0x47000000u,
                    0x3D800000u, 0x39800000u, 0x38000000u,
                    0x7FFFFFFFu, 0x4EFFFFFFu, 0x80000000u,
                    // VF00 broadcasts -- w is 1.0, x/y/z are 0.
                    0x3F800000u, 0x00000000u,
                ];
                for (int c = 0; c < broadcast.Length; c++)
                    for (int lane = 0; lane < 4; lane++)
                        x.Code.AddI32(unchecked((int)broadcast[c]));
            }
            // MAC lane masks (SmartV2ConstMacLanes): per DEST mask, bit 7 of the bytes of the packed
            // Z|S|U|O flag vector that belong to written lanes (byte k is lane k & 3, w
            // first, as the reversed MAC nibbles have it). The U bytes are always zero:
            // under FTZ nothing underflows, and EmitMacBits packs a second O copy there.
            for (int mask = 0; mask < 16; mask++)
                for (int k = 0; k < 16; k++)
                    x.Code.Add(((mask >> (k & 3)) & 1) != 0 && (k >> 2) != 2 ? (byte)0x80 : (byte)0);
            // SmartV2ConstVf0: VF00 itself, (0, 0, 0, 1) -- x first in memory.
            x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0x3F800000);
            // ConstAlign: the FMAC adder alignment vectors.
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0B800000);   // +64: 23 << 23 (AlignAddendsAvx)

            IntPtr baseAddress = JITx86ExecutableMemory.Allocate(x, x.Position);
            JITx86ExecutableMemory.NameRegionLabels(baseAddress, "smartV2 VU0 chain",
                ["syncEntry", "runEntry", "budgetEntry", "dispatch", "stopBlock", "interruptBlock",
                 "exitBlock", "teardown", "syncIdleReturn", "smartEvent", "smartMBit", "leave",
                 "smartToDispatch", "smartMaterialize", "smartAge", "smartWaitQ", "smartWaitP", "commitQ",
                 "finishEntry", "waitEntry", "table"],
                [syncEntry, runEntry, budgetEntry, dispatch, stopBlock, interruptBlock,
                 exitBlock, teardown, syncIdleReturn, smartEvent, smartMBit, leave,
                 smartToDispatch, smartMaterialize, smartAge, smartWaitQ, smartWaitP, commitQ,
                 finishEntry, waitEntry, table]);

            SmartV2RoutineTable = baseAddress + table;

            *(long*)(baseAddress + routineTableImm) = baseAddress + table;
            *(long*)(baseAddress + exitImm) = baseAddress + exitBlock;
            *(long*)(baseAddress + table + Routine.FinishProgram) = baseAddress + stopBlock;
            *(long*)(baseAddress + table + Routine.CommitQ) = baseAddress + commitQ;
            *(long*)(baseAddress + table + Routine.Interrupt) = baseAddress + interruptBlock;
            *(long*)(baseAddress + table + Routine.ManagedFinish) = (long)VU0_JITx86.NativeFinishProgramPtr;
            *(long*)(baseAddress + table + Routine.ManagedInterrupt) = (long)VU0_JITx86.NativeRaiseInterruptPtr;
            *(long*)(baseAddress + table + SmartDispatchSlot) = baseAddress + dispatch;
            *(long*)(baseAddress + table + SmartEventSlot) = baseAddress + smartEvent;
            *(long*)(baseAddress + table + SmartMBitSlot) = baseAddress + smartMBit;
            *(long*)(baseAddress + table + SmartAgeSlot) = baseAddress + smartAge;
            *(long*)(baseAddress + table + SmartWaitQSlot) = baseAddress + smartWaitQ;
            *(long*)(baseAddress + table + SmartWaitPSlot) = baseAddress + smartWaitP;
            *(long*)(baseAddress + table + SmartMaterializeSlot) = baseAddress + smartMaterialize;
            *(long*)(baseAddress + table + SmartToDispatchSlot) = baseAddress + smartToDispatch;
            *(long*)(baseAddress + table + SmartVerifyRawSlot) = baseAddress + verifyRaw;

            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm[0]) = baseAddress + budgetEntry;
            *(long*)(baseAddress + finishTargetImm[1]) = baseAddress + budgetEntry;

            _vu.SmartV2RunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.SmartV2RunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SmartV2SyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            PX86.PS2Emulator.HWController.VIFx86.VuSyncContext.Vu0SmartV2SyncCell[0] = (long)(baseAddress + syncEntry);
            _vu.SmartV2FinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
            _vu.SmartV2WaitX86 = (delegate* unmanaged<int>)(baseAddress + waitEntry);
            SmartV2ChainEntry = baseAddress + runEntry;
        }

        // Reached from dispatch when no published program can be entered at the pair at
        // Position. The VIF cache resolves it; returns whether the pair now has an entry.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeSmartV2Compile()
        {
            VU0 vu = _vu;
            int pair = (int)((vu.v0registers->position >> 1) & PairIndexMask);
            PX86.PS2Emulator.HWController.Vif.CompleteEeMicroUpload();
            return PX86.PS2Emulator.HWController.Vif.GetVu0MicroProgramCache(vu)
                .SmartV2Vu0EnsureEntry(vu.CodeMem, pair) ? 1 : 0;
        }
    }
}
