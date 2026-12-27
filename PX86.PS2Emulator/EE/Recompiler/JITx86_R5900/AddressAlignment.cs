using PX86;
namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // What the code already emitted proves about the low four bits of each guest GPR:
        // an aligned access through a base has checked them, and address arithmetic carries
        // them on. A later access whose alignment follows from it needs no check of its own.
        //
        // These are facts about the guest path, not about host registers. They hold from an
        // instruction to the next one (AlignProducer), into both copies of a delay slot
        // (AlignSnapshot, taken at the control instruction), and past a forward conditional
        // branch that is not taken when nothing else reaches the instruction after its slot.
        // Everything else -- labels, calls, tail clones -- starts with nothing known.
        internal static class AddressAlignment
        {
            private static readonly System.UInt128 ZeroRegister = 0xF;

            private static int Shift(int guest) => (guest & 31) * 4;

            private static System.UInt128 Lanes(uint guests)
            {
                System.UInt128 mask = 0;
                for (; guests != 0; guests &= guests - 1)
                    mask |= (System.UInt128)0xF << Shift(System.Numerics.BitOperations.TrailingZeroCount(guests));
                return mask;
            }

            // The start of an instruction: what the previous one left, or nothing.
            internal static void Enter(X64RegPlan p)
            {
                if (p.AlignProducer < 0 || p.AlignProducer != p.CurrentInstructionIndex - 1)
                {
                    Forget(p);
                    p.LivePointers = 0;
                }
                p.AlignProducer = -1;
            }

            internal static void Forget(X64RegPlan p)
            {
                p.AlignKnown = ZeroRegister;
                p.AlignValue = 0;
            }

            // True when (guest + imm) & mask is proven zero.
            internal static bool Proven(X64RegPlan p, int guest, int imm, int mask)
            {
                int known = (int)(uint)(p.AlignKnown >> Shift(guest)) & 0xF;
                int value = (int)(uint)(p.AlignValue >> Shift(guest)) & 0xF;
                return (known & mask) == mask && ((value + imm) & mask) == 0;
            }

            // (guest + imm) & mask was just checked to be zero.
            internal static void Learn(X64RegPlan p, int guest, int imm, int mask)
            {
                if ((guest & 31) == 0)
                    return;
                int known = (int)(uint)(p.AlignKnown >> Shift(guest)) & 0xF;
                int value = (int)(uint)(p.AlignValue >> Shift(guest)) & 0xF;
                Set(p, guest, known | mask, (value & ~mask) | (-imm & mask));
            }

            private static void Set(X64RegPlan p, int guest, int known, int value)
            {
                if ((guest & 31) == 0)
                    return;
                System.UInt128 lane = (System.UInt128)0xF << Shift(guest);
                p.AlignKnown = (p.AlignKnown & ~lane) | ((System.UInt128)(uint)(known & 0xF) << Shift(guest));
                p.AlignValue = (p.AlignValue & ~lane) | ((System.UInt128)(uint)(value & known & 0xF) << Shift(guest));
            }

            // The end of an instruction: its destination takes what its sources prove.
            internal static void Advance(X64RegPlan p, ref R5900.ICacheEntry op)
            {
                uint writes = X86BlockBuilder.GetPotentialGprWriteMask(ref op);
                int dest = -1, known = 0, value = 0;
                if (writes != 0)
                {
                    int ks = (int)(uint)(p.AlignKnown >> Shift(op.Rs)) & 0xF, vs = (int)(uint)(p.AlignValue >> Shift(op.Rs)) & 0xF;
                    int kt = (int)(uint)(p.AlignKnown >> Shift(op.Rt)) & 0xF, vt = (int)(uint)(p.AlignValue >> Shift(op.Rt)) & 0xF;
                    switch (op.Index)
                    {
                        case R5900.OpIndexes.ASM_ADDI:
                        case R5900.OpIndexes.ASM_ADDIU:
                        case R5900.OpIndexes.ASM_DADDI:
                        case R5900.OpIndexes.ASM_DADDIU:
                            dest = op.Rt; known = LowRun(ks); value = vs + op.Imm;
                            break;
                        case R5900.OpIndexes.ASM_LUI:
                            dest = op.Rt; known = 0xF; value = 0;
                            break;
                        case R5900.OpIndexes.ASM_ORI:
                            dest = op.Rt; known = ks | (op.Imm & 0xF); value = vs | op.Imm;
                            break;
                        case R5900.OpIndexes.ASM_ADD:
                        case R5900.OpIndexes.ASM_ADDU:
                        case R5900.OpIndexes.ASM_DADD:
                        case R5900.OpIndexes.ASM_DADDU:
                            dest = op.Rd; known = LowRun(ks & kt); value = vs + vt;
                            break;
                        case R5900.OpIndexes.ASM_OR:
                            dest = op.Rd; known = ks & kt; value = vs | vt;
                            break;
                        case R5900.OpIndexes.ASM_SLL:
                        case R5900.OpIndexes.ASM_DSLL:
                            int sa = (int)((op.u32 >> 6) & 31);
                            dest = op.Rd;
                            known = sa >= 4 ? 0xF : (kt << sa) | ((1 << sa) - 1);
                            value = sa >= 4 ? 0 : vt << sa;
                            break;
                    }
                    System.UInt128 lanes = Lanes(writes & ~1u);
                    p.AlignKnown &= ~lanes;
                    p.AlignValue &= ~lanes;
                    if (dest > 0)
                        Set(p, dest, known, value);
                }
                p.LivePointers &= MemoryRuns.LeavesTablesAlone(ref op) ? ~MemoryRuns.SlotsOf(writes) : 0;
                p.AlignProducer = p.CurrentInstructionIndex;
            }

            // The known bits that no carry from an unknown lower bit can reach.
            private static int LowRun(int known) => ((1 << System.Numerics.BitOperations.TrailingZeroCount(~known)) - 1) & 0xF;

            // At a control instruction: what its delay slot starts with (the link, if any, written).
            internal static void Snapshot(X64RegPlan p, ref R5900.ICacheEntry control, int index)
            {
                p.AlignSnapshotIndex = -1;
                if (p.AlignProducer < 0 || p.AlignProducer != index - 1)
                    return;
                uint writes = X86BlockBuilder.GetPotentialGprWriteMask(ref control);
                System.UInt128 lanes = Lanes(writes & ~1u);
                p.AlignSnapshotPointers = p.LivePointers & ~MemoryRuns.SlotsOf(writes);
                p.AlignSnapshotKnown = p.AlignKnown & ~lanes;
                p.AlignSnapshotValue = p.AlignValue & ~lanes;
                p.AlignSnapshotIndex = index;
            }

            // Entering a copy of the delay slot of the control instruction at index.
            internal static void EnterDelaySlot(X64RegPlan p, int index)
            {
                if (p.AlignSnapshotIndex != index)
                    return;
                p.AlignKnown = p.AlignSnapshotKnown;
                p.AlignValue = p.AlignSnapshotValue;
                p.LivePointers = p.AlignSnapshotPointers;
                p.AlignProducer = index;
            }

            // Past the not-taken side of a conditional branch: the snapshot without what the
            // delay slot writes (it may or may not have run).
            internal static void LeaveBranch(X64RegPlan p, ref R5900.ICacheEntry delay, int index)
            {
                p.AlignProducer = -1;
                if (p.AlignSnapshotIndex != index)
                    return;
                uint writes = X86BlockBuilder.GetPotentialGprWriteMask(ref delay);
                System.UInt128 lanes = Lanes(writes & ~1u);
                p.LivePointers = MemoryRuns.LeavesTablesAlone(ref delay) ? p.AlignSnapshotPointers & ~MemoryRuns.SlotsOf(writes) : 0;
                p.AlignKnown = p.AlignSnapshotKnown & ~lanes;
                p.AlignValue = p.AlignSnapshotValue & ~lanes;
                p.AlignProducer = index + 1;
            }
        }
    }
}
