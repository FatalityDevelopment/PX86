namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class SH2OnChip
    {
        private byte TIER, FTCSR, TCR, TOCR, FRTTemp, frtFlagsRead;
        private ushort FRC, OCRA, OCRB, FICR;
        private int frtPhase;
        private byte WTCSR, WTCNT, RSTCSR;
        private int wdtPhase;
        private bool wdtFlagRead, resetFlagRead;

        private void ResetFRT()
        {
            TIER = 1;
            FTCSR = TCR = FRTTemp = frtFlagsRead = 0;
            TOCR = 0xE0;
            FRC = FICR = 0;
            OCRA = OCRB = 0xFFFF;
            frtPhase = 0;
        }

        private void ResetTimers()
        {
            ResetFRT();
            WTCSR = 0x18;
            WTCNT = 0;
            RSTCSR = 0x1F;
            wdtPhase = 0;
            wdtFlagRead = resetFlagRead = false;
        }

        private int ReadFRT(uint address, int bits, out uint value)
        {
            value = 0;
            ushort compare = (TOCR & 0x10) == 0 ? OCRA : OCRB;
            if (bits == 16)
            {
                switch (address)
                {
                    case 0xFFFFFE12u: value = FRC; return 0;
                    case 0xFFFFFE14u: value = compare; return 0;
                    case 0xFFFFFE18u: value = FICR; return 0;
                    default: return -2;
                }
            }
            if (bits != 8)
                return -2;
            switch (address)
            {
                case 0xFFFFFE10u: value = TIER; return 0;
                case 0xFFFFFE11u:
                    value = FTCSR;
                    frtFlagsRead = (byte)(FTCSR & 0x8E);
                    return 0;
                case 0xFFFFFE12u: FRTTemp = (byte)FRC; value = (uint)(FRC >> 8); return 0;
                case 0xFFFFFE13u: value = FRTTemp; return 0;
                case 0xFFFFFE14u: FRTTemp = (byte)compare; value = (uint)(compare >> 8); return 0;
                case 0xFFFFFE15u: value = FRTTemp; return 0;
                case 0xFFFFFE16u: value = TCR; return 0;
                case 0xFFFFFE17u: value = TOCR; return 0;
                case 0xFFFFFE18u: FRTTemp = (byte)FICR; value = (uint)(FICR >> 8); return 0;
                case 0xFFFFFE19u: value = FRTTemp; return 0;
            }
            return -2;
        }

        private int WriteFRT(uint address, int bits, uint value)
        {
            if (bits == 16)
            {
                switch (address)
                {
                    case 0xFFFFFE12u: FRC = (ushort)value; return 0;
                    case 0xFFFFFE14u:
                        if ((TOCR & 0x10) == 0) OCRA = (ushort)value;
                        else OCRB = (ushort)value;
                        return 0;
                    default: return -2;
                }
            }
            if (bits != 8)
                return -2;
            switch (address)
            {
                case 0xFFFFFE10u: TIER = (byte)((value & 0x8Eu) | 1); return 0;
                case 0xFFFFFE11u:
                    FTCSR = (byte)((FTCSR & 0x8Eu & ~(frtFlagsRead & ~value)) | (value & 1u));
                    frtFlagsRead = 0;
                    return 0;
                case 0xFFFFFE12u:
                case 0xFFFFFE14u: FRTTemp = (byte)value; return 0;
                case 0xFFFFFE13u: FRC = (ushort)((FRTTemp << 8) | (byte)value); return 0;
                case 0xFFFFFE15u:
                    ushort compare = (ushort)((FRTTemp << 8) | (byte)value);
                    if ((TOCR & 0x10) == 0) OCRA = compare;
                    else OCRB = compare;
                    return 0;
                case 0xFFFFFE16u:
                    if ((TCR & 3) != (value & 3)) frtPhase = 0;
                    TCR = (byte)(value & 0x83u);
                    return 0;
                case 0xFFFFFE17u: TOCR = (byte)(0xE0u | (value & 0x13u)); return 0;
            }
            return -2;
        }

        public void InputCapture()
        {
            FICR = FRC;
            FTCSR |= 0x80;
        }

        private int ReadWDT(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 8)
                return -2;
            switch (address)
            {
                case 0xFFFFFE80u:
                    value = WTCSR;
                    wdtFlagRead = (WTCSR & 0x80) != 0;
                    return 0;
                case 0xFFFFFE81u: value = WTCNT; return 0;
                case 0xFFFFFE83u:
                    value = RSTCSR;
                    resetFlagRead = (RSTCSR & 0x80) != 0;
                    return 0;
            }
            return -2;
        }

        private int WriteWDT(uint address, int bits, uint value)
        {
            if (bits != 16)
                return -2;
            if (address == 0xFFFFFE80u)
            {
                switch (value >> 8)
                {
                    // The counter only accepts writes while it is running.
                    case 0x5A:
                        if ((WTCSR & 0x20) != 0) WTCNT = (byte)value;
                        return 0;
                    case 0xA5:
                        uint flag = WTCSR & 0x80u;
                        if (wdtFlagRead && (value & 0x80u) == 0) flag = 0;
                        if ((WTCSR & 7) != (value & 7)) wdtPhase = 0;
                        WTCSR = (byte)(0x18u | flag | (value & 0x67u));
                        wdtFlagRead = false;
                        // Stopping the timer (TME=0) clears WTCNT and also the
                        // interval overflow flag, so no stale ITI stays pending.
                        if ((WTCSR & 0x20) == 0)
                        {
                            WTCNT = 0;
                            WTCSR &= 0x7F;
                        }
                        return 0;
                    default: return 0;
                }
            }
            if (address == 0xFFFFFE82u)
            {
                if ((value >> 8) == 0x5A)
                    RSTCSR = (byte)((RSTCSR & 0x80) | 0x1Fu | (value & 0x60u));
                else if ((value >> 8) == 0xA5 && resetFlagRead && (value & 0x80u) == 0)
                    RSTCSR &= 0x7F;
                resetFlagRead = false;
                return 0;
            }
            return -2;
        }

        private int AdvanceTimers(int cycles)
        {
            int divisor = (TCR & 3) switch { 0 => 8, 1 => 32, 2 => 128, _ => 0 };
            if ((SBYCR & 4) == 0 && divisor != 0)
            {
                frtPhase += cycles;
                while (frtPhase >= divisor)
                {
                    frtPhase -= divisor;
                    FRC = (ushort)(FRC + 1);
                    if (FRC == 0) FTCSR |= 2;
                    if (FRC == OCRB) FTCSR |= 4;
                    if (FRC == OCRA)
                    {
                        FTCSR |= 8;
                        if ((FTCSR & 1) != 0) FRC = 0;
                    }
                }
            }
            if ((WTCSR & 0x20) == 0)
                return 0;
            divisor = (WTCSR & 7) switch { 0 => 2, 1 => 64, 2 => 128, 3 => 256, 4 => 512, 5 => 1024, 6 => 4096, _ => 8192 };
            wdtPhase += cycles;
            while (wdtPhase >= divisor)
            {
                wdtPhase -= divisor;
                WTCNT = (byte)(WTCNT + 1);
                if (WTCNT != 0) continue;
                if ((WTCSR & 0x40) == 0) WTCSR |= 0x80;
                else
                {
                    RSTCSR |= 0x80;
                    // Reset signaling and watchdog reset sequencing require the system controller.
                    if ((RSTCSR & 0x40) != 0) return -2;
                }
            }
            return 0;
        }
    }
}
