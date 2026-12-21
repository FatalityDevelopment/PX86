namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class SH2OnChip
    {
        private byte SMR, BRR, SCR, TDR, SSR, RDR;
        private byte sciFlagsRead;
        private int sciCyclesRemaining;
        private bool sciReceiving;

        private void ResetSCI()
        {
            SMR = SCR = RDR = sciFlagsRead = 0;
            BRR = TDR = 0xFF;
            SSR = 0x84;
            sciCyclesRemaining = 0;
            sciReceiving = false;
        }

        private int ReadSCI(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 8)
                return -2;

            switch (address)
            {
                case 0xFFFFFE00u: value = SMR; return 0;
                case 0xFFFFFE01u: value = BRR; return 0;
                case 0xFFFFFE02u: value = SCR; return 0;
                case 0xFFFFFE03u: value = TDR; return 0;
                case 0xFFFFFE04u:
                    value = SSR;
                    sciFlagsRead = (byte)(SSR & 0xF8);
                    return 0;
                case 0xFFFFFE05u: value = RDR; return 0;
            }
            return -2;
        }

        private int WriteSCI(uint address, int bits, uint value)
        {
            if (bits != 8)
                return -2;

            switch (address)
            {
                case 0xFFFFFE00u: SMR = (byte)value; return 0;
                case 0xFFFFFE01u: BRR = (byte)value; return 0;
                case 0xFFFFFE02u:
                    SCR = (byte)value;
                    if ((SCR & 0x20) == 0)
                    {
                        SSR |= 0x84;
                        sciFlagsRead &= 0x7F;
                        sciCyclesRemaining = 0;
                    }
                    if ((SCR & 0x10) == 0)
                        sciReceiving = false;
                    return 0;
                case 0xFFFFFE03u:
                    TDR = (byte)value;
                    return 0;
                case 0xFFFFFE04u:
                    // Status flags can only be cleared after being observed set.
                    uint clear = (uint)(sciFlagsRead & SSR) & ~value & 0xF8u;
                    if ((SCR & 0x20) == 0)
                        clear &= 0x7F;
                    SSR = (byte)((SSR & ~clear & 0xFEu) | (value & 1u));
                    if ((clear & 0x80) != 0)
                        SSR &= 0xFB;
                    sciFlagsRead = 0;
                    return 0;
                case 0xFFFFFE05u:
                    // Receive data is driven by the serial receiver, not the CPU.
                    return 0;
            }
            return -2;
        }

        private void AdvanceSCI(int cycles)
        {
            // This console has no attached serial cable or external clock source.
            // Internally clocked serial transfers still consume their normal time.
            if ((SCR & 0x02) != 0 || (SCR & 0x30) == 0)
                return;

            bool synchronous = (SMR & 0x80) != 0;
            if (synchronous && (SSR & 0x38) != 0)
                return;

            int bitCycles = (synchronous ? 16 : 128) * (BRR + 1) << ((SMR & 3) * 2);
            int frameBits = synchronous ? 8 : 1 + ((SMR & 0x40) != 0 ? 7 : 8) +
                ((SMR & 0x24) != 0 ? 1 : 0) + ((SMR & 0x08) != 0 ? 2 : 1);

            while (cycles > 0)
            {
                if (sciCyclesRemaining == 0)
                {
                    bool transmitting = (SCR & 0x20) != 0 && (SSR & 0x80) == 0;
                    // A synchronous receiver with its own clock samples the idle-high
                    // input even without a peer. Async input has no start bit.
                    sciReceiving = synchronous && (SCR & 0x10) != 0 &&
                        (transmitting || (SCR & 0x20) == 0);
                    if (!transmitting && !sciReceiving)
                        return;
                    if (transmitting)
                    {
                        SSR = (byte)((SSR | 0x80) & 0xFB);
                        sciFlagsRead &= 0x7F;
                    }
                    sciCyclesRemaining = bitCycles * frameBits;
                }

                int elapsed = Math.Min(cycles, sciCyclesRemaining);
                sciCyclesRemaining -= elapsed;
                cycles -= elapsed;
                if (sciCyclesRemaining != 0)
                    return;

                if ((SSR & 0x80) != 0)
                    SSR |= 4;
                if (sciReceiving && (SCR & 0x10) != 0)
                {
                    if ((SSR & 0x40) != 0)
                    {
                        SSR |= 0x20;
                        sciFlagsRead &= 0xDF;
                        return;
                    }
                    RDR = 0xFF;
                    SSR |= 0x40;
                    sciFlagsRead &= 0xBF;
                }
                sciReceiving = false;
            }
        }

        private void GetSCIInterrupt(ref int level, ref uint vector)
        {
            int priority = (IPRB >> 12) & 15;
            if (priority <= level)
                return;
            if ((SCR & 0x40) != 0 && (SSR & 0x38) != 0)
                vector = (uint)(VCRA >> 8);
            else if ((SCR & SSR & 0x40) != 0)
                vector = (uint)(VCRA & 0x7F);
            else if ((SCR & SSR & 0x80) != 0)
                vector = (uint)(VCRB >> 8);
            else if ((SCR & SSR & 4) != 0)
                vector = (uint)(VCRB & 0x7F);
            else
                return;
            level = priority;
        }
    }
}
