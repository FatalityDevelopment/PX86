using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        //=================================================================== Exceptions
        public bool breakOnException
        {
            get => runState->BreakOnException;
            set => runState->BreakOnException = value;
        }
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
        public const int EXC_KPrintF = -92;
        public const int InvalidExecutionMemory = -93;
        public const int BreakPointOperation = -94;
        public const int UnknownBreakPointOperation = -95;
        public const int CriticalError = -96;
        public const int MemoryNotLinked = -97;
        public const int User_Break = -98;
        public const int NotImplementedYet = -99;

        // MIPS R3000A exception model (IOP)
        public const int EXC_Interrupt = -2;  // ExcCode 0
        public const int EXC_TLB_Modification = -3;  // ExcCode 1
        public const int EXC_TLB_Load = -4;  // ExcCode 2
        public const int EXC_TLB_Store = -5;  // ExcCode 3
        public const int EXC_AddrError_LoadFetch = -6;  // ExcCode 4
        public const int EXC_AddrError_Store = -7;  // ExcCode 5
        public const int EXC_BusError_Instruction = -8;  // ExcCode 6
        public const int EXC_BusError_Data = -9;  // ExcCode 7
        public const int EXC_Syscall = -10; // ExcCode 8
        public const int EXC_Breakpoint = -11; // ExcCode 9
        public const int EXC_ReservedInstruction = -12; // ExcCode 10
        public const int EXC_CoprocessorUnusable = -13; // ExcCode 11
        public const int EXC_Overflow = -14; // ExcCode 12

        public string GetExceptionDetails(int code)
        {
            string errDetails = "{IOP ERROR}\r\n";

            if ((uint)runState->GlobalIndex < (uint)RAM.Words(execRAM))
                errDetails += $"vAddr:{((runState->GlobalIndex * 4) | runState->BaseAddress):X8};pAddr:{runState->GlobalIndex * 4:X8}={execRAM[runState->GlobalIndex]:X8}=>{R3000A.Disassemble(execRAM[runState->GlobalIndex])}\r\n";
            else
                errDetails += $"vAddr:{((runState->GlobalIndex * 4) | runState->BaseAddress):X8};pAddr:{runState->GlobalIndex * 4:X8} (GlobalIndex {runState->GlobalIndex} out of execRAM bounds [{RAM.Words(execRAM)}])\r\n";

            errDetails += "Exception: ";
            switch (code)
            {
                case NoError:
                    errDetails += "No Error";
                    break;
                case UnknownInstruction:
                    errDetails += "Unknown Instruction";
                    break;
                case User_Break:
                    errDetails += "User Break";
                    break;
                case NotImplementedYet:
                    errDetails += "Not Implemented Yet";
                    break;

                case EXC_Interrupt:
                    errDetails += "Interrupt";
                    break;
                case EXC_TLB_Modification:
                    errDetails += "TLB Modification";
                    break;
                case EXC_TLB_Load:
                    errDetails += "TLB Load";
                    break;
                case EXC_TLB_Store:
                    errDetails += "TLB Store";
                    break;
                case EXC_AddrError_LoadFetch:
                    errDetails += "Address Error Load/Fetch";
                    break;
                case EXC_AddrError_Store:
                    errDetails += "Address Error Store";
                    break;
                case EXC_BusError_Instruction:
                    errDetails += "Bus Error Instruction";
                    break;
                case EXC_BusError_Data:
                    errDetails += "Bus Error Data";
                    break;
                case EXC_Syscall:
                    errDetails += "Syscall";
                    break;
                case EXC_Breakpoint:
                    errDetails += "Breakpoint";
                    break;
                case EXC_ReservedInstruction:
                    errDetails += "Reserved Instruction";
                    break;
                case EXC_CoprocessorUnusable:
                    errDetails += "Coprocessor Unusable";
                    break;
                case EXC_Overflow:
                    errDetails += "Overflow";
                    break;
                default:
                    errDetails += $"{code} Unrecognized Exception Code";
                    break;
            }
            errDetails += "\r\n\r\n"; //EPC: " + DumpCPR(14) + "\r\nCause: " + DumpCPR(13) + "\r\nStatus: " + DumpCPR(12);

            errDetails += regDump();

            return errDetails;
        }

        public string regDump()
        {
            string ret = $"PC={Position:X8}\r\n";
            int I;

            for (I = 0; I <= 31; I++)
            {
                ret += GPr[I].u32.ToString("X8") + " ";
                ret += (R3000A.GetIOPRegStr(I) + "  ").Substring(0, 4) + "    ";

                ret += CPr[I].ToString("X8") + " ";
                ret += R3000A.GetCOP0RegStr(I) + "\r\n";
            }

            return ret;
        }
    }
}
