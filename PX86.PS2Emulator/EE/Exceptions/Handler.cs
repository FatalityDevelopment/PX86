using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Text;

using PX86.PS2Emulator.HWController;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        private static int excTrapRemaining = 0; // DIAGNOSTIC: disabled
        private static string irqTraceLast;      // DIAGNOSTIC: EE-IRQ dedupe state
        private static int irqTraceRepeats;


        public void CheckInterrupts()
        {
            runState->wasPolling = runState->PollingMode;

            uint status = CPr[12];
            uint cause = CPr[13];

            if ((status & 0x1u) == 0) return; // IE
            if ((status & 0x2u) != 0) return; // EXL
            if ((status & 0x4u) != 0) return; // ERL
            if ((status & 0x10000u) == 0) return; // EIE -- DI clears this; while clear, no interrupt is taken regardless of IE

            uint pending = status & cause & 0x0000FF00u;

            if ((pending & 0x00000C00u) == 0)
                return;

            runState->PollingMode = false;

            runState->pendingInterrupt = false;
            runState->isInterrupted = true;
            ProcessException(EXC_Interrupt);
        }

        public int ProcessException(int exceptionType)
        {
            int CP0_Index = 0;
            int CP0_Random = 1;
            int CP0_EntryLo0 = 2;
            int CP0_EntryLo1 = 3;
            int CP0_Context = 4;
            int CP0_PageMask = 5;
            int CP0_Wired = 6;
            int CP0_BadVAddr = 8;
            int CP0_EntryHi = 10;
            int CP0_Status = 12;
            int CP0_Cause = 13;
            int CP0_EPC = 14;
            int CP0_ErrorEPC = 30;

            runState->GlobalAddress = (int)(runState->BaseAddress | (runState->GlobalIndex * 4));

            uint faultAddress = (uint)runState->GlobalAddress;
            int excCode = (0 - (exceptionType + 100));

            bool isModAddr = false;
            // BadVAddr is written for TLB refill/invalid/modified and address errors.
            if (exceptionType == EXC_TLB_Modification ||
                exceptionType == EXC_TLB_Load_InstFetch ||
                exceptionType == EXC_TLB_Store ||
                exceptionType == EXC_AddressError_LoadFetch ||
                exceptionType == EXC_AddressError_Store)
            {
                if (isReadOrWrite)
                    faultAddress = (uint)runState->LoadStoreAddress;

                CPr[CP0_BadVAddr] = faultAddress;

                // EntryHi: preserve ASID low 8 bits, replace VPN2 fields from VA.
                CPr[CP0_EntryHi] = (CPr[CP0_EntryHi] & 0x000000FFu) | (faultAddress & 0xFFFFE000u);

                // Context update. Practical simplified form.
                CPr[CP0_Context] = (CPr[CP0_Context] & 0xFF80000Fu) | ((faultAddress >> 9) & 0x007FFFF0u);

                isModAddr = true;
            }

            // Cause.ExcCode
            CPr[CP0_Cause] &= ~CAUSE_EXCCODE_MASK;
            CPr[CP0_Cause] |= (uint)(excCode << 2);

            uint oldStatus = CPr[CP0_Status];
            bool oldExl = (oldStatus & SR_EXL) != 0;

            // EPC + BD
            if (!oldExl)
            {
                switch (runState->isBranching)
                {
                    case 0:
                        CPr[CP0_EPC] = (uint)runState->GlobalAddress;
                        CPr[CP0_Cause] &= ~CAUSE_BD;
                        break;
                    case 1:
                    case 2:
                        runState->isBranching = 0;
                        CPr[CP0_EPC] = (uint)runState->GlobalAddress - 4;
                        CPr[CP0_Cause] |= CAUSE_BD;
                        break;
                    default:
                        CPr[CP0_EPC] = (uint)runState->GlobalAddress;
                        CPr[CP0_Cause] &= ~CAUSE_BD;
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE Exception: Invalid isBranching value {runState->isBranching}");
                        break;
                }
            }

            // Enter exception level
            bool bev = (oldStatus & SR_BEV) != 0;

            CPr[CP0_Status] = oldStatus | SR_EXL;

            // Choose vector
            uint vector;

            // Only true refill exceptions use the refill vector.
            bool isTlbRefill =
                exceptionType == EXC_TLB_Load_InstFetch ||
                exceptionType == EXC_TLB_Store;

            if (oldExl)
            {
                // A nested exception (EXL already set) always routes through the
                // general/common vector, never the special TLB-refill or interrupt
                // entry points -- EPC above was also correctly left untouched for
                // this case.
                vector = bev ? 0xBFC00380u : 0x80000180u;
            }
            else if (exceptionType == EXC_Interrupt)
            {
                vector = bev ? 0xBFC00400u : 0x80000200u;
            }
            else if (isTlbRefill)
            {
                vector = bev ? 0xBFC00200u : 0x80000000u;
            }
            else
            {
                vector = bev ? 0xBFC00380u : 0x80000180u;
            }


            // Set new PC to exception handler
            runState->GlobalAddress = unchecked((int)vector); // This compensates for the fact that upon returning to ee.Exec1() it increments pc automatically
            uint pAddr = 0;

            tlb.TranslateAddress((uint)runState->GlobalAddress, ref runState->BaseAddress, ref pAddr, ref execRAM);
            runState->GlobalAddress = (int)(runState->BaseAddress | pAddr);
            runState->GlobalIndex = (int)pAddr / 4;
            newRAM = execRAM;
            runState->GlobalNewAddress = runState->GlobalAddress;
            runState->GlobalNewIndex = runState->GlobalIndex;

            //ConsoleOutput.PrintLine(ConsoleColor.White, $"EE Vector: {vector:X8} PC->{GlobalAddress + 4:X8} ReturnPC->{CPr[CP0_EPC]:X8}");

            return 0;
        }

    }
}
