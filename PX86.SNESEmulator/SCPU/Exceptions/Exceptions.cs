using System.Text;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public string GetExceptionDetails(int code)
        {
            string description;

            switch (code)
            {
                case UnknownInstruction:
                    description = "Unknown Instruction";
                    break;

                case HardwareUnavailable:
                    description = "Hardware Unavailable";
                    break;

                default:
                    description = "Unrecognized Error";
                    break;
            }

            return $"S-CPU ERROR: {description} ({code})\r\n" + regDump();
        }

        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public string regDump()
        {
            if (GPr == null || P == null || PBR == null || DBR == null || runState == null)
                return "S-CPU registers are not initialized.\r\n";

            StringBuilder text = new StringBuilder();
            text.AppendLine($"PC={Position:X6} Opcode={runState->Opcode:X2} Count={runState->Count}");
            text.AppendLine($"A={GPr[A].u16:X4} X={GPr[X].u16:X4} Y={GPr[Y].u16:X4} S={GPr[S].u16:X4} D={GPr[D].u16:X4}");
            text.AppendLine($"P={*P:X2} PBR={*PBR:X2} DBR={*DBR:X2} E={(runState->Emulation ? 1 : 0)}");
            text.AppendLine($"TMP={GPr[TMP].u32:X8} DATA={GPr[DATA].u32:X8}");
            text.AppendLine($"N={((*P & FLAG_N) != 0 ? 1 : 0)} V={((*P & FLAG_V) != 0 ? 1 : 0)} M={((*P & FLAG_M) != 0 ? 1 : 0)} X={((*P & FLAG_X) != 0 ? 1 : 0)}");
            text.AppendLine($"D={((*P & FLAG_D) != 0 ? 1 : 0)} I={((*P & FLAG_I) != 0 ? 1 : 0)} Z={((*P & FLAG_Z) != 0 ? 1 : 0)} C={((*P & FLAG_C) != 0 ? 1 : 0)}");
            text.AppendLine($"IRQ={runState->IRQ} NMI={runState->NMI} Waiting={runState->Waiting} Stopped={runState->Stopped}");
            return text.ToString();
        }
    }
}
