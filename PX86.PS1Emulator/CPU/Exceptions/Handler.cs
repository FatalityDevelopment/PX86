using PX86.PS1Emulator.Memory;
using GTEAsm = PX86.GTE;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace PX86.PS1Emulator.CPU
{
    public partial class CPU
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe bool CheckInterrupts(uint instruction)
        {
            runState->wasPolling = runState->PollingMode;

            uint stat = RAM.HW_REGS[0x70 >> 2];
            uint mask = RAM.HW_REGS[0x74 >> 2];
            if ((stat & mask & 0x7FFu) != 0)
                CPr[13] |= 0x00000400u;
            else
                CPr[13] &= ~0x00000400u;

            if ((CPr[12] & 1u) == 0 || (CPr[12] & CPr[13] & 0xFF00u) == 0)
                return false;

            if (runState->isBranching > 0)
                return false;

            // On PS1 silicon an IRQ coincident with a COP2 command does not
            // suppress the command. EPC still points to that command; the BIOS
            // advances its saved PC to avoid executing it twice. COP2 register
            // transfers and branches do not have this behavior.
            if ((instruction & 0xFE000000u) == 0x4A000000u &&
                (CPr[12] & 0x40000000u) != 0)
            {
                int index = GTEAsm.Fetch(instruction);
                if (index >= 0)
                {
                    GTEAsm.ICacheEntry op = default;
                    GTEAsm.FetchRegs(instruction, index, &op);
                    gte.ExecTable[index](this, gte, ref op);
                    gte.CommandCount++;
                }
            }

            runState->isParked = false;
            runState->isInterrupted = true;
            ProcessException(EXC_Interrupt);
            return true;
        }
        private unsafe int ProcessException(int exceptionType)
        {
            runState->isInterrupted = true;
            if (runState->LoadReg != 0) GPr[runState->LoadReg].u32 = runState->LoadValue;
            runState->LoadReg = runState->NextLoadReg = 0;
            runState->PollingMode = false;

            uint status = CPr[12];
            uint cause = CPr[13];

            runState->GlobalAddress = Position;
            uint savedPc = (uint)runState->GlobalAddress;

            uint excCode = (uint)((0 - (exceptionType + 2)) & 0x1F);

            cause &= ~0xC000007Cu;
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
            runState->OldRam = runState->NewRam = (byte)(execRAM == RAM.MainRAM ? 1 : 0);
            runState->NewBaseAddress = runState->BaseAddress;
            runState->GlobalMaxIndex = ExecWords(execRAM) - 1;

            runState->isParked = false;
            return 0;
        }
    }
}
