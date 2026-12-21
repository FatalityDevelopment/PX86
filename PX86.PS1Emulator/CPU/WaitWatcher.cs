using System.Runtime.CompilerServices;
using ICacheEntry = PX86.R3000A.ICacheEntry;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {

        private const int WAIT_MAX_LOOP_DISTANCE = 12;
        public long PollingCounter = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetectPollingLoop(bool currentlyInDelaySlot = true)
        {
            int branchIndex = runState->GlobalIndex - (currentlyInDelaySlot ? 1 : 0);
            int delayIndex = branchIndex + 1;
            int targetIndex = runState->GlobalNewIndex;
            if (targetIndex < 0 || branchIndex <= targetIndex ||
                branchIndex - targetIndex > WAIT_MAX_LOOP_DISTANCE ||
                (uint)delayIndex >= (uint)ExecWords(execRAM))
                return;

            // As on EE, reject any register dependency carried from one
            // iteration to the next. R3000A loads become visible only after
            // the following instruction has read its operands.
            uint defined = 1, readBeforeDefined = 0, written = 0;
            uint pending = 0, loadBases = 0;
            for (int i = targetIndex; i <= delayIndex; i++)
            {
                ref ICacheEntry e = ref ICache[i];
                if (!e.cacheValid)
                    return;
                uint word = e.u32;
                uint op = word >> 26;
                uint rs = 1u << (int)((word >> 21) & 31);
                uint rt = 1u << (int)((word >> 16) & 31);
                uint rd = 1u << (int)((word >> 11) & 31);
                uint reads = 0, writes = 0, delayed = 0;

                if (i == branchIndex)
                {
                    switch (op)
                    {
                        case 4: case 5: // BEQ/BNE
                            reads = rs | rt; break;
                        case 6: case 7: // BLEZ/BGTZ
                            if (((word >> 16) & 31) != 0) return;
                            reads = rs; break;
                        case 1: // BLTZ/BGEZ, not branch-and-link
                            if (((word >> 16) & 31) > 1) return;
                            reads = rs; break;
                        default: return;
                    }
                    if (i + 1 + (short)word != targetIndex)
                        return;
                }
                else
                {
                    switch (op)
                    {
                        case 0:
                            if (word == 0) break;
                            switch (word & 63)
                            {
                                case 0x24: case 0x25: case 0x26: case 0x27:
                                case 0x2A: case 0x2B:
                                    reads = rs | rt; writes = rd; break;
                                default: return;
                            }
                            break;
                        case 0x0F: // LUI
                            writes = rt; break;
                        case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E:
                            reads = rs; writes = rt; break;
                        case 0x20: case 0x21: case 0x23: case 0x24: case 0x25:
                            reads = rs; delayed = rt; loadBases |= rs; break;
                        case 0x10: // MFC0
                            if (((word >> 21) & 31) != 0) return;
                            delayed = rt; break;
                        default: return;
                    }
                }

                readBeforeDefined |= reads & ~defined;
                writes &= ~1u;
                delayed &= ~1u;
                written |= writes | delayed;
                // A direct write cancels an older pending load to that GPR;
                // a second delayed load replaces it, matching Interpreter.cs.
                defined |= (pending & ~delayed) | writes;
                pending = delayed;
            }

            // Do not park across a pending delay-slot load. Restrict memory
            // polling to invariant address registers; dynamic status/FIFO
            // classification is repeated at the taken back edge.
            if (pending != 0 || (readBeforeDefined & written) != 0 ||
                (loadBases & written) != 0)
                return;

            // One owner per marked cache range, including overlapping loops.
            for (int i = targetIndex; i <= delayIndex; i++)
                if (ICache[i].isPolling)
                    ClearPollingRange(i);
            for (int i = targetIndex; i <= delayIndex; i++)
            {
                ICache[i].isPolling = true;
                ICache[i].pollStart = targetIndex;
                ICache[i].pollEnd = delayIndex;
            }
        }

        private bool PollingReadsAreSafe(int start, int end)
        {
            if ((CPr[12] & 0x00010000u) != 0 || runState->LoadReg != 0)
                return false;
            for (int i = start; i <= end; i++)
            {
                uint word = ICache[i].u32;
                uint op = word >> 26;
                if (op is not (0x20 or 0x21 or 0x23 or 0x24 or 0x25))
                    continue;
                uint address = unchecked(GPr[(int)((word >> 21) & 31)].u32 + (uint)(int)(short)word);
                uint segment = address >> 29;
                if (segment is not (0u or 4u or 5u))
                    return false;
                uint physical = address & 0x1FFFFFFFu;
                // Ordinary RAM, scratchpad and ROM reads have no side effects.
                if (physical < 0x00800000u ||
                    (physical >= 0x1F800000u && physical < 0x1F800400u && segment != 5) ||
                    (physical >= 0x1FC00000u && physical < 0x1FC80000u))
                    continue;

                // Only known non-consuming status registers. In particular,
                // never skip SIO/CD/MDEC/GPUREAD FIFO accesses or timer MODE
                // reads (which clear flags). Check width for byte-only CD I/O.
                if (physical == 0x1F801800u || physical == 0x1F801803u)
                {
                    if (op is 0x20 or 0x24) continue;
                    return false;
                }
                if (physical == 0x1F801814u || physical == 0x1F801824u)
                {
                    if (op == 0x23) continue;
                    return false;
                }
                uint reg = physical & ~3u;
                if (reg is 0x1F801044u or 0x1F801054u or 0x1F801070u or 0x1F801074u or
                    0x1F8010F0u or 0x1F8010F4u or 0x1F801100u or 0x1F801108u or
                    0x1F801110u or 0x1F801118u or 0x1F801120u or 0x1F801128u)
                    continue;
                if (reg >= 0x1F801080u && reg <= 0x1F8010ECu)
                    continue;
                if (reg >= 0x1F801C00u && reg <= 0x1F801E7Cu)
                    continue;
                return false;
            }
            return true;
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
