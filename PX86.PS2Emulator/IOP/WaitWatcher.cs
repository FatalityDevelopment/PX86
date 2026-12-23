using OpIndexes = global::PX86.R3000A.OpIndexes;
using PX86.PS2Emulator.HWController;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

using PX86;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {

        private const int WAIT_MAX_LOOP_DISTANCE = 12;
        public long PollingCounter = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetectPollingLoop(bool currentlyInDelaySlot = true)
        {
            int branchIndex;
            int delayIndex;

            if (currentlyInDelaySlot)
            {
                if (runState->GlobalIndex <= 0)
                    return;

                delayIndex = runState->GlobalIndex;
                branchIndex = runState->GlobalIndex - 1;
            }
            else
            {
                if (runState->GlobalIndex < 0)
                    return;

                branchIndex = runState->GlobalIndex;
                delayIndex = runState->GlobalIndex + 1;

                if ((uint)delayIndex >= (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(ICache))
                    return;
            }

            int targetIndex = runState->GlobalNewIndex;

            if (targetIndex >= branchIndex)
                return;

            int distance = branchIndex - targetIndex;
            if ((distance <= 0) || (distance > WAIT_MAX_LOOP_DISTANCE))
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                if (i == branchIndex)
                    continue;

                ref ICacheEntry e = ref ICache[i];

                if (e.u32 == 0)
                    continue;

                switch (e.Index)
                {
                    case global::PX86.R3000A.OpIndexes.ASM_LB:
                    case global::PX86.R3000A.OpIndexes.ASM_LBU:
                    case global::PX86.R3000A.OpIndexes.ASM_LH:
                    case global::PX86.R3000A.OpIndexes.ASM_LHU:
                    case global::PX86.R3000A.OpIndexes.ASM_LW:
                    case global::PX86.R3000A.OpIndexes.ASM_AND:
                    case global::PX86.R3000A.OpIndexes.ASM_ANDI:
                    case global::PX86.R3000A.OpIndexes.ASM_OR:
                    case global::PX86.R3000A.OpIndexes.ASM_ORI:
                    case global::PX86.R3000A.OpIndexes.ASM_XOR:
                    case global::PX86.R3000A.OpIndexes.ASM_XORI:
                    case global::PX86.R3000A.OpIndexes.ASM_NOR:
                    case global::PX86.R3000A.OpIndexes.ASM_SLT:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTI:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTU:
                    case global::PX86.R3000A.OpIndexes.ASM_SLTIU:
                    case global::PX86.R3000A.OpIndexes.ASM_MFC0:
                        break;

                    default:
                        return;
                }
            }

            uint* loop = stackalloc uint[WAIT_MAX_LOOP_DISTANCE + 2];
            for (int i = targetIndex; i <= delayIndex; i++)
                loop[i - targetIndex] = ICache[i].u32;
            if (PollingLoopCarriesGprState(new ReadOnlySpan<uint>(loop, delayIndex - targetIndex + 1)))
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                ICache[i].isPolling = true;
                ICache[i].pollStart = targetIndex;
                ICache[i].pollEnd = delayIndex;
            }
        }

        // A load-only loop can still do real work: a linked-list search repeats
        // lw a1, 16(a1), and parking it spends a whole slice per node. It is a poll only
        // when no register carries a value from one iteration to the next. words: the loop
        // from its head to its branch and the delay slot, the last two. The iteration is
        // taken as it repeats: the delay slot first, then the head to the branch, so a poll
        // that loads in its delay slot and tests at the head stays one.
        internal static bool PollingLoopCarriesGprState(ReadOnlySpan<uint> words)
        {
            uint defined = 1; // zero never carries state
            uint readBeforeDefined = 0;
            uint written = 0;
            for (int n = 0; n < words.Length; n++)
            {
                uint word = words[n == 0 ? words.Length - 1 : n - 1];
                if (word == 0)
                    continue;
                uint rs = 1u << (int)((word >> 21) & 31);
                uint rt = 1u << (int)((word >> 16) & 31);
                uint rd = 1u << (int)((word >> 11) & 31);
                uint reads = 0, writes = 0;
                switch (word >> 26)
                {
                    case 0x00:
                        switch (word & 63)
                        {
                            case 0x24: case 0x25: case 0x26: case 0x27: // AND/OR/XOR/NOR
                            case 0x2A: case 0x2B: // SLT/SLTU
                                reads = rs | rt; writes = rd; break;
                            default: return true;
                        }
                        break;
                    case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E: // immediate compare/logic
                    case 0x20: case 0x21: case 0x23: case 0x24: case 0x25: // LB/LH/LW/LBU/LHU
                        reads = rs; writes = rt; break;
                    case 0x04: case 0x05: // BEQ/BNE
                        reads = rs | rt; break;
                    case 0x01: case 0x06: case 0x07: // sign branches; a link writes the same RA every time
                    case 0x2F: // CACHE
                        reads = rs; break;
                    case 0x02: case 0x03: // J/JAL
                        break;
                    case 0x10:
                        if (((word >> 21) & 31) != 0) return true;
                        writes = rt; break; // MFC0
                    default: return true;
                }

                readBeforeDefined |= reads & ~defined;
                written |= writes & ~1u;
                defined |= writes;
            }
            return (readBeforeDefined & written) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearPollingRange(int index)
        {
            ref ICacheEntry e = ref ICache[index];

            int start = e.pollStart;
            int end = e.pollEnd;

            if (!e.isPolling)
            {
                e.pollStart = 0;
                e.pollEnd = 0;
                return;
            }

            for (int i = start; i <= end; i++)
            {
                ICache[i].isPolling = false;
                ICache[i].pollStart = 0;
                ICache[i].pollEnd = 0;
            }
        }
    }
}
