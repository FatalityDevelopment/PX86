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
