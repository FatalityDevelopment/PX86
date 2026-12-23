namespace PX86.SNESEmulator.SMP
{
    // The sound CPU's boot service, in place of its mask ROM at $FFC0-$FFFF. While the ROM is
    // mapped, execution in that window runs here instead of fetching opcodes. It clears the zero
    // page, announces itself as $AA/$BB on ports 0/1, waits for $CC, then takes blocks from the
    // S-CPU: ports 2/3 hold an address, port 1 a data byte, port 0 the running index that is
    // echoed back. A block command with port 1 clear starts the program at that address.
    //
    // Each step makes the port access it starts with and runs up to the next one, taking the
    // SPC700 clocks that work costs, so both CPUs see every port change at the hardware's time.
    // PC names the step (the points sound drivers re-enter the ROM by), and is all the state.
    public unsafe partial class SMP
    {
        private const ushort IPLReset = 0xFFC0, IPLClear = 0xFFC5, IPLReady = 0xFFC9, IPLReadyHigh = 0xFFCC,
            IPLWaitStart = 0xFFCF, IPLBlock = 0xFFD6, IPLWaitIndex = 0xFFDA, IPLTakeByte = 0xFFDE,
            IPLStoreByte = 0xFFE0, IPLCheckEnd = 0xFFEB, IPLCommand = 0xFFEF, IPLCommandIndex = 0xFFF3,
            IPLAcknowledge = 0xFFF5;

        // What a data read of the window returns: the reset vector; the rest is not code to read.
        internal static readonly byte[] IPLView = CreateIPLView();

        private static byte[] CreateIPLView()
        {
            byte[] view = new byte[0x40];
            view[0x3E] = unchecked((byte)IPLReset);
            view[0x3F] = IPLReset >> 8;
            return view;
        }

        // One step at PC. Clocks are spent on runState->Count; the caller advances the timers.
        private int RunIPL()
        {
            long before = runState->Count;
            // Direct-page operands follow the P flag here as everywhere else.
            ushort page = (ushort)((*P & FLAG_P) != 0 ? 0x100 : 0);
            ushort next;
            int clocks, difference;
            switch (GPr[PC].u16)
            {
                case IPLReset:
                    GPr[X].u8 = GPr[SP].u8 = 0xEF;
                    GPr[A].u8 = 0;
                    clocks = 6;
                    next = IPLClear;
                    break;

                case IPLClear:
                    if (bus.Write_SMP(this, (ushort)(page | GPr[X].u8), A, 8) < 0) return HardwareUnavailable;
                    GPr[X].u8--;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z) | GPr[X].u8 & FLAG_N | (GPr[X].u8 == 0 ? FLAG_Z : 0));
                    clocks = GPr[X].u8 != 0 ? 10 : 8;
                    next = GPr[X].u8 != 0 ? IPLClear : IPLReady;
                    break;

                case IPLReady:
                    GPr[TMP].u8 = 0xAA;
                    if (bus.Write_SMP(this, (ushort)(page | 0xF4), TMP, 8) < 0) return HardwareUnavailable;
                    clocks = 5;
                    next = IPLReadyHigh;
                    break;

                case IPLReadyHigh:
                    GPr[TMP].u8 = 0xBB;
                    if (bus.Write_SMP(this, (ushort)(page | 0xF5), TMP, 8) < 0) return HardwareUnavailable;
                    clocks = 5;
                    next = IPLWaitStart;
                    break;

                case IPLWaitStart:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF4), TMP, 8) < 0) return HardwareUnavailable;
                    difference = GPr[TMP].u8 - 0xCC;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z | FLAG_C) | difference & FLAG_N | (difference == 0 ? FLAG_Z : 0) | (difference >= 0 ? FLAG_C : 0));
                    clocks = difference != 0 ? 9 : 11;
                    next = difference != 0 ? IPLWaitStart : IPLCommand;
                    break;

                // A block starts when the index returns to zero.
                case IPLBlock:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF4), Y, 8) < 0) return HardwareUnavailable;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z) | GPr[Y].u8 & FLAG_N | (GPr[Y].u8 == 0 ? FLAG_Z : 0));
                    clocks = GPr[Y].u8 != 0 ? 7 : 5;
                    next = GPr[Y].u8 != 0 ? IPLBlock : IPLWaitIndex;
                    break;

                // The expected index: its byte is ready. An index past it ends the block.
                case IPLWaitIndex:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF4), TMP, 8) < 0) return HardwareUnavailable;
                    difference = GPr[Y].u8 - GPr[TMP].u8;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z | FLAG_C) | difference & FLAG_N | ((byte)difference == 0 ? FLAG_Z : 0) | (difference >= 0 ? FLAG_C : 0));
                    if (difference == 0) { clocks = 5; next = IPLTakeByte; }
                    else if ((difference & FLAG_N) == 0) { clocks = 11; next = IPLWaitIndex; }
                    else { clocks = 9; next = IPLCheckEnd; }
                    break;

                case IPLTakeByte:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF5), A, 8) < 0) return HardwareUnavailable;
                    clocks = 3;
                    next = IPLStoreByte;
                    break;

                case IPLStoreByte:
                {
                    if (bus.Write_SMP(this, (ushort)(page | 0xF4), Y, 8) < 0) return HardwareUnavailable;
                    if (bus.Read_SMP(this, page, TMP, 8) < 0) return HardwareUnavailable;
                    int target = GPr[TMP].u8;
                    if (bus.Read_SMP(this, (ushort)(page | 1), TMP, 8) < 0) return HardwareUnavailable;
                    target |= GPr[TMP].u8 << 8;
                    if (bus.Write_SMP(this, (ushort)(target + GPr[Y].u8), A, 8) < 0) return HardwareUnavailable;
                    byte result = ++GPr[Y].u8;
                    clocks = 17;
                    next = IPLWaitIndex;
                    if (result == 0)
                    {
                        // 256 bytes taken: the next page of the target.
                        if (bus.Read_SMP(this, (ushort)(page | 1), TMP, 8) < 0) return HardwareUnavailable;
                        result = ++GPr[TMP].u8;
                        if (bus.Write_SMP(this, (ushort)(page | 1), TMP, 8) < 0) return HardwareUnavailable;
                        clocks = (result & FLAG_N) == 0 ? 23 : 21;
                        if ((result & FLAG_N) != 0) next = IPLCheckEnd;
                    }
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z) | result & FLAG_N | (result == 0 ? FLAG_Z : 0));
                    break;
                }

                // Read again: the first read may have caught the port while it changed.
                case IPLCheckEnd:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF4), TMP, 8) < 0) return HardwareUnavailable;
                    difference = GPr[Y].u8 - GPr[TMP].u8;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z | FLAG_C) | difference & FLAG_N | ((byte)difference == 0 ? FLAG_Z : 0) | (difference >= 0 ? FLAG_C : 0));
                    clocks = (difference & FLAG_N) == 0 ? 7 : 5;
                    next = (difference & FLAG_N) == 0 ? IPLWaitIndex : IPLCommand;
                    break;

                case IPLCommand:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF6), A, 8) < 0) return HardwareUnavailable;
                    if (bus.Read_SMP(this, (ushort)(page | 0xF7), Y, 8) < 0) return HardwareUnavailable;
                    if (bus.Write_SMP(this, page, A, 8) < 0) return HardwareUnavailable;
                    if (bus.Write_SMP(this, (ushort)(page | 1), Y, 8) < 0) return HardwareUnavailable;
                    clocks = 10;
                    next = IPLCommandIndex;
                    break;

                case IPLCommandIndex:
                    if (bus.Read_SMP(this, (ushort)(page | 0xF4), A, 8) < 0) return HardwareUnavailable;
                    if (bus.Read_SMP(this, (ushort)(page | 0xF5), Y, 8) < 0) return HardwareUnavailable;
                    clocks = 5;
                    next = IPLAcknowledge;
                    break;

                case IPLAcknowledge:
                    if (bus.Write_SMP(this, (ushort)(page | 0xF4), A, 8) < 0) return HardwareUnavailable;
                    GPr[A].u8 = GPr[X].u8 = GPr[Y].u8;
                    *P = (byte)(*P & ~(FLAG_N | FLAG_Z) | GPr[X].u8 & FLAG_N | (GPr[X].u8 == 0 ? FLAG_Z : 0));
                    clocks = 12;
                    next = IPLBlock;
                    if (GPr[X].u8 == 0)
                    {
                        if (bus.Read_SMP(this, 0, TMP, 8) < 0) return HardwareUnavailable;
                        int start = GPr[TMP].u8;
                        if (bus.Read_SMP(this, 1, TMP, 8) < 0) return HardwareUnavailable;
                        next = (ushort)(start | GPr[TMP].u8 << 8);
                        clocks = 16;
                    }
                    break;

                default:
                    return HardwareUnavailable;
            }
            GPr[PC].u16 = next;
            runState->GlobalIndex = next;
            runState->Count = before + clocks;
            return 0;
        }

        public int IPLJump(ushort target)
        {
            GPr[PC].u16 = target;
            branchTaken = true;
            return 0;
        }
    }
}
