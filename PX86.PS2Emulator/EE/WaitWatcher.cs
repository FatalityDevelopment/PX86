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

            for (int i = targetIndex; i <= delayIndex; i++)
            {
                ICache[i].isPolling = true;
                ICache[i].pollStart = targetIndex;
                ICache[i].pollEnd = delayIndex;
            }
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
