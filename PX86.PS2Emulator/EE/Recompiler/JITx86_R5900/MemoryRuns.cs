using PX86;
using System;
using static global::PX86.PS2Emulator.EE.EE;
using MacroOpIndexes = global::PX86.OpIndexes;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // Accesses through one base register that nothing writes in between: the base's address
        // range is looked up once, and the host pointer it gives serves all of them.
        //
        // A pointer holds host address = pointer + imm for every access of its group. It is made
        // from the page entries of the lowest and the highest byte the group touches, at most
        // 4 KB apart: both pages must have the same entry (they then lie in one backing), and the
        // base must have the alignment every access needs. Any other case -- hardware, unmapped,
        // watched or guarded pages, code pages for stores, a misaligned base -- leaves the
        // pointer zero, and the accesses run the ordinary code, out of line, each exactly as it
        // would on its own.
        //
        // Loads (and SQC2, which goes by the load table) and stores have a pointer each, in the
        // block frame. A pointer stands from one instruction to the next as the alignment facts
        // do (AddressAlignment), until its base is written or an instruction runs that is not
        // known to leave the page tables alone. A hardware access can change them: its rare path
        // zeroes the pointers standing there (EmitDropPointers).
        //
        // Accesses that follow each other directly through one pointer are one run: one test in
        // front, then only the accesses. Its out-of-line copy runs every one of them.
        internal static class MemoryRuns
        {
            internal sealed class Run
            {
                public int First, Last;
                public int Resume;
                public int Guest0 = -1, Guest1 = -1;
            }

            private struct Access
            {
                public int Base, Imm, Size;
                public bool Store, Macro;
                public int Slot => Base + (Store ? 32 : 0);
                public int AlignMask => Size - 1;
            }

            private const int WindowBytes = 4096;
            private const int LookAhead = 96;

            private static int SlotDisp(int slot) => slot < 32
                ? X86BlockEmitter.LocalLoadPointerRsp + slot * 8
                : X86BlockEmitter.LocalStorePointerRsp + (slot - 32) * 8;

            private static bool Describe(ref R5900.ICacheEntry op, out Access a)
            {
                a = default;
                a.Base = op.Rs & 31;
                a.Imm = op.Imm;
                if (op.Index == -2)
                {
                    if (op.MacroIndex == MacroOpIndexes.ASM_MACRO_LQC2)
                    {
                        if (op.Ft == 0)
                            return false;
                    }
                    else if (op.MacroIndex != MacroOpIndexes.ASM_MACRO_SQC2)
                        return false;
                    a.Imm = op.MacroOffset16;
                    a.Macro = true;
                    a.Size = 16;
                    return a.Base != 0;
                }
                switch (op.Index)
                {
                    case R5900.OpIndexes.ASM_LB:
                    case R5900.OpIndexes.ASM_LBU: a.Size = 1; break;
                    case R5900.OpIndexes.ASM_LH:
                    case R5900.OpIndexes.ASM_LHU: a.Size = 2; break;
                    case R5900.OpIndexes.ASM_LW:
                    case R5900.OpIndexes.ASM_LWU: a.Size = 4; break;
                    case R5900.OpIndexes.ASM_LD: a.Size = 8; break;
                    case R5900.OpIndexes.ASM_LQ: a.Size = 16; break;
                    case R5900.OpIndexes.ASM_LWC1: a.Size = 4; return a.Base != 0;
                    case R5900.OpIndexes.ASM_SB: a.Size = 1; a.Store = true; break;
                    case R5900.OpIndexes.ASM_SH: a.Size = 2; a.Store = true; break;
                    case R5900.OpIndexes.ASM_SW:
                    case R5900.OpIndexes.ASM_SWC1: a.Size = 4; a.Store = true; break;
                    case R5900.OpIndexes.ASM_SD: a.Size = 8; a.Store = true; break;
                    case R5900.OpIndexes.ASM_SQ: a.Size = 16; a.Store = true; break;
                    default: return false;
                }
                return a.Base != 0 && (a.Store || op.Rt != 0);
            }

            // An instruction that cannot change the page tables other than through a memory
            // access's rare path.
            internal static bool LeavesTablesAlone(ref R5900.ICacheEntry op)
            {
                if (op.Index == -2)
                    return op.MacroIndex != MacroOpIndexes.ASM_MACRO_CTC2 &&
                           op.MacroIndex != MacroOpIndexes.ASM_MACRO_VCALLMS &&
                           op.MacroIndex != MacroOpIndexes.ASM_MACRO_VCALLMSR;
                return op.Index == R5900.OpIndexes.ASM_NOP || X86BlockBuilder.IsVu0NeutralOp(op.Index) ||
                       X86BlockBuilder.IsTlbMemoryOp(op.Index);
            }

            internal static ulong SlotsOf(uint guests) => guests | ((ulong)guests << 32);

            // The range and alignment a group has so far, and whether one more access fits.
            private struct Group
            {
                public int Low, High, Mask, Value;

                public bool TryAdd(in Access a)
                {
                    int low = Math.Min(Low, a.Imm), high = Math.Max(High, a.Imm + a.Size);
                    int value = -a.Imm & a.AlignMask;
                    int common = Mask & a.AlignMask;
                    if (high - low > WindowBytes || ((Value ^ value) & common) != 0)
                        return false;
                    Low = low;
                    High = high;
                    Mask |= a.AlignMask;
                    Value |= value;
                    return true;
                }

                public readonly bool Covers(in Access a) =>
                    a.Imm >= Low && a.Imm + a.Size <= High && (Mask & a.AlignMask) == a.AlignMask &&
                    ((Value + a.Imm) & a.AlignMask) == 0;
            }

            // At a plain instruction of a chain block (its label set, nothing of it emitted):
            // when it starts a run through a pointer worth having, the run's front is emitted and
            // the accesses from first to p.MemoryRun.Last are then emitted by EmitAccess.
            // interrupted: an index another path can enter at, or that the builder does not emit
            // as a plain instruction. joined: one where proven facts end.
            internal static void Begin(X64Emitter x, X64RegPlan p, X86InstructionSet set, DecodedOps cache, int first,
                int pendingCount, Func<int, bool> interrupted, Func<int, bool> joined)
            {
                if (p.CompileMode != X86CompileMode.Chain || !Instructions.EE.PointerTablesNear(out int loadDisp, out int storeDisp))
                    return;
                if (!Describe(ref cache[first], out Access head))
                    return;
                bool factsStand = p.AlignProducer >= 0 && p.AlignProducer == first - 1;
                ulong live = factsStand ? p.LivePointers : 0;
                int slot = head.Slot;
                bool standing = (live & (1ul << slot)) != 0;
                Group group = default;
                if (standing)
                {
                    group = new Group { Low = p.PointerLow[slot], High = p.PointerHigh[slot], Mask = p.PointerMask[slot], Value = p.PointerValue[slot] };
                    standing = group.Covers(head);
                }
                if (!standing)
                {
                    group = new Group { Low = head.Imm, High = head.Imm + head.Size, Mask = head.AlignMask, Value = -head.Imm & head.AlignMask };
                    if (HardwareBase(cache, first, head.Base))
                        return;
                }

                // The accesses that follow directly.
                int last = first;
                int macros = head.Macro ? 1 : 0;
                uint macroLoads = 0;
                bool gateNear = set.Vu0GateNear(out int runningDisp);
                if (head.Macro && !gateNear)
                    return;
                if (head.Macro)
                    macroLoads |= PX86.PS2Emulator.VU.VU0.VU0.MacroVfWriteMask(cache[first].MacroIndex, cache[first].u32);
                bool baseWritten = (X86BlockBuilder.GetPotentialGprWriteMask(ref cache[first]) & (1u << head.Base)) != 0;
                while (!baseWritten && !interrupted(last + 1) && cache.IsCached(last + 1) &&
                       Describe(ref cache[last + 1], out Access next) && next.Slot == slot && next.Macro == head.Macro &&
                       (standing ? group.Covers(next) : group.TryAdd(next)))
                {
                    last++;
                    if (next.Macro)
                    {
                        macros++;
                        macroLoads |= PX86.PS2Emulator.VU.VU0.VU0.MacroVfWriteMask(cache[last].MacroIndex, cache[last].u32);
                    }
                    baseWritten = (X86BlockBuilder.GetPotentialGprWriteMask(ref cache[last]) & (1u << head.Base)) != 0;
                }

                bool keep = false;
                if (!standing)
                {
                    // What the pointer saves against what making it costs, in instructions; an
                    // access past a conditional branch counts for less.
                    int gain = 7 * (last - first + 1) + 3 * (macros > 1 ? macros - 1 : 0) - 11;
                    if (!baseWritten)
                    {
                        Group wider = group;
                        int later = LaterGain(cache, last + 1, slot, ref wider, joined);
                        if (later > 2)
                        {
                            keep = true;
                            group = wider;
                            gain += later - 1;
                        }
                    }
                    if (gain < 2)
                        return;
                }

                if (macros != 0)
                    MacroArithmetic.FlushSticky(x, p);
                Run run = new Run { First = first, Last = last };
                int bad0 = -1, bad1 = -1, bad2 = -1, miss = -1;
                if (standing)
                {
                    x.Mov64(X64Reg.RCX, X86BlockEmitter.FrameBase, SlotDisp(slot));
                    x.Test64RegReg(X64Reg.RCX, X64Reg.RCX);
                    miss = x.JzRel32Placeholder();
                }
                else
                {
                    int tableDisp = head.Store ? storeDisp : loadDisp;
                    if (p.GprCacheProducer < 0 || p.GprCacheProducer != first - 1)
                        GprCache.Clear(p);
                    GprCache.Read32(x, p, X64Reg.RDX, head.Base);
                    EmitPage(x, X64Reg.RCX, group.Low);
                    EmitPage(x, X64Reg.RAX, group.High - 1);
                    x.Mov64BaseIndexScale8Disp32(X64Reg.RCX, X64Reg.RBP, X64Reg.RCX, tableDisp);
                    x.Cmp64BaseIndexScaleDisp(X64Reg.RCX, X64Reg.RBP, X64Reg.RAX, 3, tableDisp);
                    bad0 = x.JnzRel32Placeholder();
                    x.Test64RegReg(X64Reg.RCX, X64Reg.RCX);
                    bad1 = x.JzRel32Placeholder();
                    if (group.Mask != 0 && !(factsStand && AddressAlignment.Proven(p, head.Base, -group.Value, group.Mask)))
                    {
                        if (group.Value == 0)
                            x.Test32Imm(X64Reg.RDX, group.Mask);
                        else
                        {
                            x.Lea32(X64Reg.RAX, X64Reg.RDX, -group.Value);
                            x.Test32Imm(X64Reg.RAX, group.Mask);
                        }
                        bad2 = x.JnzRel32Placeholder();
                    }
                    x.Add64RegReg(X64Reg.RCX, X64Reg.RDX);
                    if (keep)
                    {
                        x.MovMem64(X86BlockEmitter.FrameBase, SlotDisp(slot), X64Reg.RCX);
                        p.PointerLow[slot] = group.Low;
                        p.PointerHigh[slot] = group.High;
                        p.PointerMask[slot] = group.Mask;
                        p.PointerValue[slot] = group.Value;
                    }
                }

                System.UInt128 alignKnown = p.AlignKnown, alignValue = p.AlignValue;
                ulong liveInRun = keep ? live | (1ul << slot) : live;
                int vu0Running = -1;
                if (macros != 0)
                {
                    // One test for the run: VU0 idle here stays idle through it. What the plan
                    // knew of VU0 ends at the run, whose out-of-line copy may let VU0 run.
                    x.TestMem8Imm8(X64Reg.RBP, runningDisp, 1);
                    vu0Running = x.JnzRel32Placeholder();
                    p.Vu0ClampProducer = -1;
                    p.Vu0ClampSlotProducer = -1;
                    p.Vu0Xmm0Producer = -1;
                    p.Vu0KnownIdle = true;
                    p.Vu0KnownIdleProducer = first - 1;
                    p.Vu0SmartNotedVf = 0;
                    p.Vu0SmartParkCleared = false;
                    if (macroLoads != 0)
                        set.EmitNoteVfWrites(x, p, macroLoads);
                    p.Vu0SmartNoteProducer = first - 1;
                }
                p.MemoryRun = run;
                p.LivePointers = liveInRun;
                if (!factsStand)
                {
                    // The pointers' facts and the alignment's end at the same places.
                    AddressAlignment.Forget(p);
                    alignKnown = p.AlignKnown;
                    alignValue = p.AlignValue;
                    p.AlignProducer = first - 1;
                }

                ulong liveCold = liveInRun;
                bool zero = keep;
                int entry = standing ? miss : bad0;
                x.AddColdPath(entry, c =>
                {
                    if (bad1 >= 0) c.PatchRel32(bad1, c.Position);
                    if (bad2 >= 0) c.PatchRel32(bad2, c.Position);
                    if (zero)
                        c.MovMem64Imm32(X86BlockEmitter.FrameBase, SlotDisp(slot), 0);
                    if (vu0Running >= 0) c.PatchRel32(vu0Running, c.Position);
                    int savedIndex = p.CurrentInstructionIndex, savedBranch = p.DelaySlotBranchIndex, savedPending = p.PendingCountCycles;
                    bool savedConstants = p.EnableKnownGprConstants;
                    p.EnableKnownGprConstants = false;     // as of the block's end by now
                    p.DelaySlotBranchIndex = -1;
                    p.GprCacheProducer = -1;
                    p.FpuNormalizedProducer = -1;
                    p.FpuOperandCacheProducer = -1;
                    p.Vu0KnownIdle = false;
                    p.Vu0ClampProducer = -1;
                    p.Vu0ClampSlotProducer = -1;
                    p.Vu0Xmm0Producer = -1;
                    p.Vu0SmartNoteProducer = -1;
                    p.Vu0StickyLanes = 0;
                    p.AlignKnown = alignKnown;
                    p.AlignValue = alignValue;
                    p.AlignProducer = first - 1;
                    p.LivePointers = liveCold;
                    X86BlockEmitter.EmitRetireCount(c, p, pendingCount);
                    for (int i = first; i <= last; i++)
                    {
                        p.CurrentInstructionIndex = i;
                        p.GprCacheWantMask = 0;
                        p.GprCacheNearMask = 0;
                        p.FpuOperandCacheWantMask = 0;
                        p.FpuOperandCacheRepeatMask = 0;
                        p.PendingCountCycles = 0;
                        if (!set.TryEmit(c, p, ref cache[i]))
                            throw new InvalidOperationException("EE JIT: a memory run's access was emitted in line but not out of line.");
                        X86BlockEmitter.EmitRetireCount(c, p, 1);
                    }
                    X86BlockEmitter.EmitRetireCount(c, p, -(pendingCount + last - first + 1));
                    // The GPR cache as the run leaves it: the bank has every value.
                    if (run.Guest0 > 0)
                        c.Mov64(GprCache.Hosts[0], p.GPrBase, X64RegPlan.GprOffset(run.Guest0));
                    if (run.Guest1 > 0)
                        c.Mov64(GprCache.Hosts[1], p.GPrBase, X64RegPlan.GprOffset(run.Guest1));
                    c.PatchRel32(c.JmpRel32Placeholder(), run.Resume);
                    p.CurrentInstructionIndex = savedIndex;
                    p.DelaySlotBranchIndex = savedBranch;
                    p.PendingCountCycles = savedPending;
                    p.EnableKnownGprConstants = savedConstants;
                }, liveCold);
            }

            // After the instruction at index was emitted and the plan advanced past it.
            internal static void End(X64Emitter x, X64RegPlan p, int index)
            {
                Run run = p.MemoryRun;
                if (run == null || index != run.Last)
                    return;
                run.Resume = x.Position;
                if (p.GprCacheProducer == index)
                {
                    run.Guest0 = p.GprCacheGuest[0];
                    run.Guest1 = p.GprCacheGuest[1];
                }
                p.MemoryRun = null;
                p.Vu0KnownIdle = false;
                p.Vu0SmartNoteProducer = -1;
            }

            internal static bool Contains(X64RegPlan p, int index) =>
                p.MemoryRun != null && index >= p.MemoryRun.First && index <= p.MemoryRun.Last;

            // The access at the current instruction, when it belongs to a run: RCX is its
            // pointer, which no access body writes. The host address is [RCX + imm].
            internal static bool Enter(X64Emitter x, X64RegPlan p, int baseReg, int imm, int alignMask)
            {
                if (!Contains(p, p.CurrentInstructionIndex))
                    return false;
                if (alignMask != 0)
                    AddressAlignment.Learn(p, baseReg, imm, alignMask);
                p.MemoryHostBase = X64Reg.RCX;
                p.MemoryHostOffset = X64Reg.RSP;       // no index: the displacement below
                x.PointerDisp = imm;
                return true;
            }

            internal static void Leave(X64Emitter x, X64RegPlan p)
            {
                p.MemoryHostBase = X64Reg.R11;
                p.MemoryHostOffset = X64Reg.RCX;
                x.PointerDisp = 0;
            }

            // Every pointer standing at a hardware access, after it ran.
            internal static void EmitDropPointers(X64Emitter x, ulong live)
            {
                for (; live != 0; live &= live - 1)
                    x.MovMem64Imm32(X86BlockEmitter.FrameBase, SlotDisp(System.Numerics.BitOperations.TrailingZeroCount(live)), 0);
            }

            private static void EmitPage(X64Emitter x, X64Reg dst, int offset)
            {
                if (offset == 0)
                    x.MovReg32Reg32(dst, X64Reg.RDX);
                else
                    x.Lea32(dst, X64Reg.RDX, offset);
                x.Shr32Imm(dst, 12);
            }

            // The instructions later accesses through the pointer save, widening the group to
            // the ones counted.
            private static int LaterGain(DecodedOps cache, int from, int slot, ref Group group, Func<int, bool> joined)
            {
                int gain = 0, weight = 4;
                uint baseBit = 1u << (slot & 31);
                bool inRun = false;
                int end = Math.Min(cache.Count - 1, from + LookAhead);
                for (int k = from; k <= end && cache.IsCached(k) && !joined(k); k++)
                {
                    ref R5900.ICacheEntry op = ref cache[k];
                    if (X86BlockBuilder.IsForwardConditional(ref op, k))
                    {
                        // Its delay slot takes no pointer; what it writes ends the group.
                        if (++k > end || !cache.IsCached(k) || weight == 1 ||
                            (X86BlockBuilder.GetPotentialGprWriteMask(ref cache[k]) & baseBit) != 0 || !LeavesTablesAlone(ref cache[k]))
                            break;
                        weight >>= 1;
                        inRun = false;
                        continue;
                    }
                    if (!LeavesTablesAlone(ref op))
                        break;
                    if (Describe(ref op, out Access a) && a.Slot == slot && group.TryAdd(a))
                    {
                        gain += (inRun ? 7 : 4) * weight;
                        inRun = true;
                    }
                    else
                        inRun = false;
                    if ((X86BlockBuilder.GetPotentialGprWriteMask(ref op) & baseBit) != 0)
                        break;
                }
                return gain >> 2;
            }

            // The base was just made by a LUI of a hardware page: its accesses never go by the
            // tables. Only a choice of code: either way gives the same result.
            private static bool HardwareBase(DecodedOps cache, int index, int baseReg)
            {
                for (int k = index - 1; k >= Math.Max(0, index - 12) && cache.IsCached(k); k--)
                    if ((X86BlockBuilder.GetPotentialGprWriteMask(ref cache[k]) & (1u << baseReg)) != 0)
                    {
                        int high = cache[k].Imm & 0x1FFF;
                        return cache[k].Index == R5900.OpIndexes.ASM_LUI && high >= 0x1000 && high < 0x1FC0;
                    }
                return false;
            }
        }
    }
}
