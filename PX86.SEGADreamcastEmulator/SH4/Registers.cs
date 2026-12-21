namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        // R0-R7 bank switching follows SR.MD && SR.RB; GPr[0..7] always holds the
        // active bank and GPr[R0_BANK..R7_BANK] the inactive one.
        internal void SetSR(uint value)
        {
            uint old = GPr[SR].u32;
            value &= SR_MASK;
            bool oldBank = (old & (SR_MD | SR_RB)) == (SR_MD | SR_RB);
            bool newBank = (value & (SR_MD | SR_RB)) == (SR_MD | SR_RB);
            if (oldBank != newBank)
            {
                for (int i = 0; i < 8; i++)
                {
                    Register temp = GPr[i];
                    GPr[i] = GPr[R0_BANK + i];
                    GPr[R0_BANK + i] = temp;
                }
            }
            GPr[SR].u32 = value;
            runState->ICachePtr = IntPtr.Zero;
            runState->ChainStop = true;
        }

        // FR0-15 always holds the active bank, XF0-15 the other (FPSCR.FR).
        internal void SetFPSCR(uint value)
        {
            value &= FPSCR_MASK;
            if (((GPr[FPSCR].u32 ^ value) & FPSCR_FR) != 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    Register temp = GPr[FR0 + i];
                    GPr[FR0 + i] = GPr[XF0 + i];
                    GPr[XF0 + i] = temp;
                }
            }
            GPr[FPSCR].u32 = value;
            runState->ICachePtr = IntPtr.Zero;
            runState->ChainStop = true;
        }

        public string regDump()
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"PC={Position:X8} PR={GPr[PR].u32:X8} SR={GPr[SR].u32:X8} GBR={GPr[GBR].u32:X8} VBR={GPr[VBR].u32:X8}");
            text.AppendLine($"SSR={GPr[SSR].u32:X8} SPC={GPr[SPC].u32:X8} SGR={GPr[SGR].u32:X8} MACH={GPr[MACH].u32:X8} MACL={GPr[MACL].u32:X8} FPSCR={GPr[FPSCR].u32:X8} FPUL={GPr[FPUL].u32:X8}");
            for (int i = 0; i < 16; i++)
            {
                text.Append($"R{i}={GPr[i].u32:X8} ");
                if ((i & 3) == 3) text.AppendLine();
            }
            for (int i = 0; i < 16; i++)
            {
                text.Append($"FR{i}={GPr[FR0 + i].u32:X8} ");
                if ((i & 3) == 3) text.AppendLine();
            }
            return text.ToString();
        }
    }
}
