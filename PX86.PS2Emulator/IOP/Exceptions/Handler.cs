using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace PX86.PS2Emulator.IOP
{
    public partial class IOP
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe bool CheckInterrupts()
        {
            runState->wasPolling = runState->PollingMode;

            uint stat = RAM.IOP_HW_REGS[IOP_Intc.I_STAT];
            uint mask = RAM.IOP_HW_REGS[IOP_Intc.I_MASK];
            uint ctrl = RAM.IOP_HW_REGS[IOP_Intc.I_CTRL];
            bool externalIrqPending = (ctrl & 1u) != 0 && (stat & mask) != 0;

            if (externalIrqPending)
                CPr[13] |= 0x00000400u;
            else
                CPr[13] &= ~0x00000400u;

            if (!externalIrqPending)
                return false;

            if ((CPr[12] & 0x00000401u) != 0x00000401u)
                return false;

            if (runState->isBranching > 0)
                return false;

            runState->isParked = false;
            runState->isInterrupted = true;
            ProcessException(EXC_Interrupt);
            return true;
        }
        private unsafe int ProcessException(int exceptionType)
        {
            runState->isInterrupted = true;

            uint status = CPr[12];
            uint cause = CPr[13];

            runState->GlobalAddress = (int)(runState->BaseAddress | (runState->GlobalIndex * 4));
            uint savedPc = (uint)runState->GlobalAddress;

            uint excCode = (uint)((0 - (exceptionType + 2)) & 0x1F);

            cause &= ~0x7Fu;
            cause |= excCode << 2;

            if (runState->isBranching > 0)
            {
                CPr[14] = savedPc - 4;
                cause |= 0x80000000u;
                runState->isBranching = 0;
            }
            else
            {
                CPr[14] = savedPc;
                cause &= ~0x80000000u;
            }

            CPr[13] = cause;

            CPr[12] = (status & ~0x3Fu) | ((status & 0x0Fu) << 2);

            uint vector = (CPr[12] & 0x00400000u) != 0
                ? 0xBFC00180u
                : 0x80000080u;

            Position = unchecked((int)vector);
            runState->OldRam = runState->NewRam = (byte)(execRAM == RAM.IOP ? 1 : 0);
            runState->NewBaseAddress = runState->BaseAddress;
            runState->GlobalMaxIndex = RAM.Words(execRAM) - 1;

            runState->isParked = false;
            return 0;
        }
    }
}
