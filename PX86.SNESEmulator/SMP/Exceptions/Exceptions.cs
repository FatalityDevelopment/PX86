using System.Text;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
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

            return $"SMP ERROR: {description} ({code})\r\n" + regDump();
        }

        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;

        public string regDump()
        {
            if (GPr == null || P == null || runState == null)
                return "SMP registers are not initialized.\r\n";

            StringBuilder text = new StringBuilder();
            text.AppendLine($"PC={GPr[PC].u16:X4} Opcode={runState->Opcode:X2} Count={runState->Count}");
            text.AppendLine($"A={GPr[A].u8:X2} X={GPr[X].u8:X2} Y={GPr[Y].u8:X2} SP={GPr[SP].u8:X2}");
            text.AppendLine($"P={*P:X2} TMP={GPr[TMP].u16:X4} DATA={GPr[DATA].u16:X4}");
            text.AppendLine($"N={((*P & FLAG_N) != 0 ? 1 : 0)} V={((*P & FLAG_V) != 0 ? 1 : 0)} P={((*P & FLAG_P) != 0 ? 1 : 0)} B={((*P & FLAG_B) != 0 ? 1 : 0)}");
            text.AppendLine($"H={((*P & FLAG_H) != 0 ? 1 : 0)} I={((*P & FLAG_I) != 0 ? 1 : 0)} Z={((*P & FLAG_Z) != 0 ? 1 : 0)} C={((*P & FLAG_C) != 0 ? 1 : 0)}");
            text.AppendLine($"Waiting={runState->Waiting} Stopped={runState->Stopped}");
            return text.ToString();
        }
    }
}
