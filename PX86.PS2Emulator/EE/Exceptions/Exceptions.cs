using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;

using System.Text;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        public bool breakOnException = true;
        public bool logTLBEntries = false;
        public bool BreakOnException
        {
            get
            {
                return breakOnException;
            }
            set
            {
                breakOnException = value;
            }

        }
        public bool LogTLBEntries
        {
            get
            {
                return logTLBEntries;
            }
            set
            {
                logTLBEntries = value;
            }

        }

        public const int NoError = 0;
        public const int UnknownInstruction = -1;
        public const int FastBootReturn = -2;
        public const int InvalidExecutionMemory = -3;
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        public const int MemoryNotLinked = -97;
        public const int User_Break = -98;
        public const int NotImplementedYet = -99;

        // EE Exception Model (Cause.ExcCode)
        public const int EXC_Interrupt = -100; // ExcCode 0
        public const int EXC_TLB_Modification = -101; // ExcCode 1
        public const int EXC_TLB_Load_InstFetch = -102; // ExcCode 2
        public const int EXC_TLB_Store = -103; // ExcCode 3
        public const int EXC_AddressError_LoadFetch = -104; // ExcCode 4
        public const int EXC_AddressError_Store = -105; // ExcCode 5
        public const int EXC_BusError_Instruction = -106; // ExcCode 6
        public const int EXC_BusError_Data = -107; // ExcCode 7
        public const int EXC_Syscall = -108; // ExcCode 8
        public const int EXC_Break = -109; // ExcCode 9
        public const int EXC_ReservedInstruction = -110; // ExcCode 10
        public const int EXC_CoprocessorUnusable = -111; // ExcCode 11
        public const int EXC_ArithmeticOverflow = -112; // ExcCode 12
        public const int EXC_Trap = -113; // ExcCode 13
        public const int EXC_FloatingPoint = -115; // ExcCode 15
        public const int EXC_Watchpoint = -116; // ExcCode 16

        public const int EXC_Unknown = -199;

        public const uint SR_EXL = 0x00000002;
        public const uint SR_BEV = 0x00400000;
        public const uint CAUSE_BD = 0x80000000;
        public const uint CAUSE_EXCCODE_MASK = 0x0000007C;


        public unsafe string GetExceptionDetails(int code)
        {
            string errDetails = "\r\n=============================={EE ERROR}==============================\r\n";

            if (runState->GlobalIndex >= RAM.Words(execRAM)) runState->GlobalIndex = RAM.Words(execRAM) - 1;

            errDetails += $"vBase:{runState->BaseAddress:X8};vAddr:{((runState->GlobalIndex * 4) | runState->BaseAddress):X8};pAddr:{runState->GlobalIndex * 4:X8}={execRAM[runState->GlobalIndex]:X8}=>{R5900.Disassemble(execRAM[runState->GlobalIndex])}\r\n";

            errDetails += "----------------------------------------\r\n";
            errDetails += $"EPC:{CPr[14]:X8};ErrorEPC:{CPr[30]:X8};\r\nCause:{CPr[13]:X8};Status:{CPr[12]:X8}\r\n";
            // BadVAddr (CP0 r8) is the address the faulting access targeted. Bus/address
            // errors reported only a PC before this, which on a JIT block tells you where
            // the code was but not what it touched.
            errDetails += $"BadVAddr:{CPr[8]:X8}\r\n";
            errDetails += $"Exception [{code}]: ";

            switch (code)
            {
                case NoError:
                    errDetails += "No Error";
                    break;
                case UnknownInstruction:
                    errDetails += "Unknown Instruction";
                    break;
                case MemoryNotLinked:
                    errDetails += "Memory Not Linked";
                    break;
                case User_Break:
                    errDetails += "User Break";
                    break;
                case NotImplementedYet:
                    errDetails += "Not Implemented Yet";
                    break;
                case EXC_Interrupt:
                    errDetails += "Interrupt Exception";
                    break;
                case EXC_TLB_Modification:
                    errDetails += "TLB Modification Exception";
                    break;
                case EXC_TLB_Load_InstFetch:
                    errDetails += "TLB Load or Instruction Fetch Miss";
                    break;
                case EXC_TLB_Store:
                    errDetails += "TLB Store Miss";
                    break;
                case EXC_AddressError_LoadFetch:
                    errDetails += "Address Error (Load / Instruction Fetch)";
                    break;
                case EXC_AddressError_Store:
                    errDetails += "Address Error (Store)";
                    break;
                case EXC_BusError_Instruction:
                    errDetails += "Bus Error (Instruction Fetch)";
                    break;
                case EXC_BusError_Data:
                    errDetails += "Bus Error (Data Load/Store)";
                    break;
                case EXC_Syscall:
                    errDetails += "Syscall Exception";
                    break;
                case EXC_Break:
                    errDetails += "Break Exception";
                    break;
                case EXC_ReservedInstruction:
                    errDetails += "Reserved Instruction Exception";
                    break;
                case EXC_CoprocessorUnusable:
                    errDetails += "Coprocessor Unusable Exception";
                    break;
                case EXC_ArithmeticOverflow:
                    errDetails += "Arithmetic Overflow Exception";
                    break;
                case EXC_Trap:
                    errDetails += "Trap Exception (TEQ/TNE/TGE/TLT)";
                    break;
                case EXC_FloatingPoint:
                    errDetails += "Floating-Point Exception";
                    break;
                case EXC_Watchpoint:
                    errDetails += "Watchpoint Exception";
                    break;

                case EXC_Unknown:
                default:
                    errDetails += "Unknown Exception";
                    break;
            }

            errDetails += "\r\n\r\n";
            errDetails += regDump();

            return errDetails;
        }

        public string regDump()
        {
            string ret = $"PC={Position:X8}\r\n";
            int I;

            for (I = 0; I < 32; I++)
            {
                ret += GPr[I].s32_4.ToString("X8") + " ";
                ret += GPr[I].s32_3.ToString("X8") + " ";
                ret += GPr[I].s32_2.ToString("X8") + " ";
                ret += GPr[I].s32_1.ToString("X8") + " ";
                ret += (R5900.GetEERegStr(I) + "  ").Substring(0, 4) + "    ";

                ret += FPr[I].u32.ToString("X8") + " ";
                ret += (R5900.GetCOP1RegStr(I) + "  ").Substring(0, 4) + "    ";

                ret += CPr[I].ToString("X8") + " ";
                ret += R5900.GetCOP0RegStr(I) + "\r\n";
            }
            ret += "\r\n";

            I = 0;
            ret += HIloSA[I].s32_4.ToString("X8") + " ";
            ret += HIloSA[I].s32_3.ToString("X8") + " ";
            ret += HIloSA[I].s32_2.ToString("X8") + " ";
            ret += HIloSA[I].s32_1.ToString("X8") + " HI    ";
            ret += HIloSA1[I].s32_4.ToString("X8") + " ";
            ret += HIloSA1[I].s32_3.ToString("X8") + " ";
            ret += HIloSA1[I].s32_2.ToString("X8") + " ";
            ret += HIloSA1[I].s32_1.ToString("X8") + " HI1\r\n";

            I++;
            ret += HIloSA[I].s32_4.ToString("X8") + " ";
            ret += HIloSA[I].s32_3.ToString("X8") + " ";
            ret += HIloSA[I].s32_2.ToString("X8") + " ";
            ret += HIloSA[I].s32_1.ToString("X8") + " LO    ";
            ret += HIloSA1[I].s32_4.ToString("X8") + " ";
            ret += HIloSA1[I].s32_3.ToString("X8") + " ";
            ret += HIloSA1[I].s32_2.ToString("X8") + " ";
            ret += HIloSA1[I].s32_1.ToString("X8") + " LO1\r\n";

            I++;
            ret += HIloSA[I].s32_4.ToString("X8") + " ";
            ret += HIloSA[I].s32_3.ToString("X8") + " ";
            ret += HIloSA[I].s32_2.ToString("X8") + " ";
            ret += HIloSA[I].s32_1.ToString("X8") + " SA    ";
            ret += HIloSA1[I].s32_4.ToString("X8") + " ";
            ret += HIloSA1[I].s32_3.ToString("X8") + " ";
            ret += HIloSA1[I].s32_2.ToString("X8") + " ";
            ret += HIloSA1[I].s32_1.ToString("X8") + " SA1\r\n";

            return ret;
        }
    }
}
