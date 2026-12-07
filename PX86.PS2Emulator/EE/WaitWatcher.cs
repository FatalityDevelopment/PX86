using PX86;
using PX86.PS2Emulator.Memory;

using PX86.PS2Emulator.VU.VU0;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {

        private const int WAIT_MAX_LOOP_DISTANCE = 12;
        public long PollingCounter = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DetectPollingLoop(bool inDelaySlot = true)
        {
            int branchIndex;
            int delayIndex;

            if (inDelaySlot)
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

                if ((uint)delayIndex >= (uint)ICache.Length)
                    return;
            }

            int targetIndex = runState->GlobalNewIndex;

            if ((uint)branchIndex >= (uint)ICache.Length ||
                (uint)targetIndex >= (uint)ICache.Length)
                return;

            if (targetIndex >= branchIndex)
                return;

            int distance = branchIndex - targetIndex;
            if ((distance <= 0) || (distance > WAIT_MAX_LOOP_DISTANCE))
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                if (i == branchIndex)
                    continue;

                ref R5900.ICacheEntry e = ref ICache[i];

                if (e.u32 == 0)
                    continue;

                switch (e.Index)
                {
                    case R5900.OpIndexes.ASM_NOP:
                    case R5900.OpIndexes.ASM_LB:
                    case R5900.OpIndexes.ASM_LBU:
                    case R5900.OpIndexes.ASM_LH:
                    case R5900.OpIndexes.ASM_LHU:
                    case R5900.OpIndexes.ASM_LW:
                    case R5900.OpIndexes.ASM_LWU:
                    case R5900.OpIndexes.ASM_LWL:
                    case R5900.OpIndexes.ASM_LWR:
                    case R5900.OpIndexes.ASM_LD:
                    case R5900.OpIndexes.ASM_LDL:
                    case R5900.OpIndexes.ASM_LDR:
                    case R5900.OpIndexes.ASM_LQ:
                    case R5900.OpIndexes.ASM_LUI:
                    case R5900.OpIndexes.ASM_AND:
                    case R5900.OpIndexes.ASM_ANDI:
                    case R5900.OpIndexes.ASM_OR:
                    case R5900.OpIndexes.ASM_ORI:
                    case R5900.OpIndexes.ASM_XOR:
                    case R5900.OpIndexes.ASM_XORI:
                    case R5900.OpIndexes.ASM_NOR:
                    case R5900.OpIndexes.ASM_SLT:
                    case R5900.OpIndexes.ASM_SLTI:
                    case R5900.OpIndexes.ASM_SLTU:
                    case R5900.OpIndexes.ASM_SLTIU:
                    case R5900.OpIndexes.ASM_SYNC:
                    case R5900.OpIndexes.ASM_SYNC_P:
                    case R5900.OpIndexes.ASM_PREF:
                    case R5900.OpIndexes.ASM_CACHE:
                        break;

                    default:
                        return;
                }
            }

            if (PollingLoopCarriesGprState(ICache, targetIndex, branchIndex, delayIndex))
                return;

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                ICache[i].isPolling = true;
                ICache[i].pollStart = targetIndex;
                ICache[i].pollEnd = delayIndex;
            }
        }

        // A load-only loop can still do real work: GTA's list searches repeatedly
        // execute lw a1, 16(a1). Parking that loop advances a whole scheduler slice
        // per node instead of its instruction cycles. Only park when every GPR read
        // either stays invariant or has been replaced earlier in this iteration.
        internal static bool PollingLoopCarriesGprState(R5900.ICacheEntry[] cache,
            int start, int branch, int end)
        {
            uint defined = 1; // zero never carries state
            uint readBeforeDefined = 0;
            uint written = 0;
            for (int i = start; i <= end; i++)
            {
                uint word = cache[i].u32;
                uint rs = 1u << (int)((word >> 21) & 31);
                uint rt = 1u << (int)((word >> 16) & 31);
                uint rd = 1u << (int)((word >> 11) & 31);
                uint reads = 0, writes = 0;
                switch (word >> 26)
                {
                    case 0:
                        if (word == 0 || (word & 63) == 0x0F) break; // NOP/SYNC
                        switch (word & 63)
                        {
                            case 0x24: case 0x25: case 0x26: case 0x27: // AND/OR/XOR/NOR
                            case 0x2A: case 0x2B: // SLT/SLTU
                                reads = rs | rt; writes = rd; break;
                            default: return true;
                        }
                        break;
                    case 0x0F: // LUI
                        writes = rt; break;
                    case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E:
                        reads = rs; writes = rt; break; // immediate compare/logic
                    case 0x1E: // LQ
                    case 0x20: case 0x21: case 0x23: case 0x24: case 0x25: case 0x27: case 0x37:
                        reads = rs; writes = rt; break; // full integer loads
                    case 0x1A: case 0x1B: case 0x22: case 0x26: // LDL/LDR/LWL/LWR merge old Rt
                        reads = rs | rt; writes = rt; break;
                    case 0x04: case 0x05: case 0x14: case 0x15:
                        reads = rs | rt; break; // BEQ/BNE and likely forms
                    case 0x01:
                        if ((word & 0x00100000) != 0) return true; // link writes RA
                        reads = rs; break;
                    case 0x06: case 0x07: case 0x16: case 0x17:
                        reads = rs; break; // sign branches
                    case 0x10: case 0x11: case 0x12:
                        if (((word >> 21) & 31) != 8) return true; // coprocessor condition branch
                        break;
                    case 0x2F: case 0x33: // CACHE/PREF
                        reads = rs; break;
                    default: return true;
                }

                readBeforeDefined |= reads & ~defined;
                written |= writes & ~1u;
                // A likely exit branch annuls its delay slot on the continuing path.
                // Such a slot cannot initialize a register used later in the loop.
                uint previous = i > start ? cache[i - 1].u32 : 0;
                uint op = previous >> 26;
                bool annulled = i - 1 != branch &&
                    ((op >= 0x14 && op <= 0x17) ||
                     (op == 1 && ((previous >> 16) & 2) != 0) ||
                     (op >= 0x10 && op <= 0x12 && ((previous >> 16) & 2) != 0));
                if (!annulled)
                    defined |= writes;
            }
            return (readBeforeDefined & written) != 0;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearPollingRange(int index)
        {
            ref R5900.ICacheEntry e = ref ICache[index];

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

        public void DebugShowAllPollingRanges()
        {
            bool inRange = false;
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"Detected EE ROM0 Polling Ranges:");
            for (int i = 0; i < EE_ROM0_Cache.Length; i++)
            {
                ref var cache = ref EE_ROM0_Cache[i];

                if (cache.cacheValid && cache.isPolling)
                {
                    if (!inRange)
                    {
                        ConsoleOutput.Print(ConsoleColor.Cyan, $"    {cache.iAddress:X8} -> ");
                        inRange = true;
                    }
                }
                else
                {
                    if (inRange)
                    {
                        ref var cache1 = ref EE_RAM_Cache[i - 1];

                        ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"{cache1.iAddress:X8}");
                        inRange = false;
                    }
                }
            }
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"Detected EE RAM Polling Ranges:");
            for (int i = 0; i < EE_RAM_Cache.Length; i++)
            {
                ref var cache = ref EE_RAM_Cache[i];

                if (cache.cacheValid && cache.isPolling)
                {
                    if (!inRange)
                    {
                        ConsoleOutput.Print(ConsoleColor.Cyan, $"    {cache.iAddress:X8} -> ");
                        inRange = true;
                    }
                }
                else
                {
                    if (inRange)
                    {
                        ref var cache1 = ref EE_RAM_Cache[i - 1];

                        ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"{cache1.iAddress:X8}");
                        inRange = false;
                    }
                }
            }
        }
    }
}
