using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class SH2OnChip
    {
        private readonly bool slave;
        private byte CCR, SBYCR;
        internal bool StandbySelected => (SBYCR & 0x80) != 0;
        internal bool NmiPending { get; private set; }
        internal void SignalNmi()
        {
            NmiPending = true;
            DMAOR |= 2; // NMIF suspends SH7604 DMA until software clears it.
        }
        internal void AcknowledgeNmi(bool standby)
        {
            NmiPending = false;
            if (standby)
            {
                ResetFRT();
                ResetSCI();
            }
        }
        internal byte CacheControl => CCR;
        private ushort BCR1, BCR2, WCR, MCR;
        private byte RTCSR, RTCNT, RTCOR;
        private bool refreshFlagRead;
        private int refreshPhase;
        private ushort SDRAMMode;
        private ushort IPRA, IPRB, VCRA, VCRB, VCRC, VCRD, VCRWDT, ICR;
        internal string InterruptMetrics => $"SH2 INTC IPRA={IPRA:X4} IPRB={IPRB:X4} FRT={TIER:X2}/{FTCSR:X2}/{FRC:X4} WDT={WTCSR:X2}/{WTCNT:X2}";

        public SH2OnChip(bool slave)
        {
            this.slave = slave;
            Reset();
        }

        public void Reset()
        {
            CCR = SBYCR = 0;
            NmiPending = false;
            BCR1 = (ushort)(0x03F0 | (slave ? 0x8000 : 0));
            BCR2 = 0x00FC;
            WCR = 0xAAFF;
            MCR = 0;
            RTCSR = RTCNT = RTCOR = 0;
            refreshFlagRead = false;
            refreshPhase = 0;
            SDRAMMode = 0;
            IPRA = IPRB = VCRA = VCRB = VCRC = VCRD = VCRWDT = 0;
            ICR = 0x8000;
            ResetTimers();
            ResetDMA();
            ResetSCI();
            DVCR = 0;
        }

        // The user break controller (hardware breakpoints for development): programs clear it at
        // start-up. It keeps its reset value of zero and raises no breaks.
        private static bool UserBreak(uint address, int bits) =>
            address >= 0xFFFFFF40u && address <= 0xFFFFFF7Fu && bits is 8 or 16 or 32;

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            // Unassigned on-chip I/O aperture: no peripheral or writable state.
            if (address >= 0xFFFFFE20u && address <= 0xFFFFFE59u &&
                (bits == 8 || (bits == 16 && (address & 1u) == 0)))
                return 0;
            if (address >= 0xFFFFFE00u && address <= 0xFFFFFE05u)
                return ReadSCI(address, bits, out value);
            if (address >= 0xFFFFFF00u && address <= 0xFFFFFF1Fu)
                return ReadDIVU(address, bits, out value);
            // Reserved longwords in the DMAC register aperture have no device state.
            if (bits == 32 && (address is 0xFFFFFFA4u or 0xFFFFFFACu or 0xFFFFFFB4u or 0xFFFFFFB8u or 0xFFFFFFBCu))
                return 0;
            if (UserBreak(address, bits)) return 0;
            if (address is 0xFFFFFE71u or 0xFFFFFE72u or >= 0xFFFFFF80u and <= 0xFFFFFFB0u)
                return ReadDMA(address, bits, out value);
            if (address >= 0xFFFFFE10u && address <= 0xFFFFFE19u)
                return ReadFRT(address, bits, out value);
            if (address >= 0xFFFFFE80u && address <= 0xFFFFFE83u)
                return ReadWDT(address, bits, out value);
            if (address == 0xFFFFFE91u && bits == 8)
            {
                value = SBYCR;
                return 0;
            }
            if (address == 0xFFFFFE92u && (bits is 8 or 16))
            {
                value = bits == 16 ? ((uint)CCR << 8) | CCR : CCR;
                return 0;
            }
            if (address is >= 0xFFFFFE60u and <= 0xFFFFFE69u or >= 0xFFFFFEE0u and <= 0xFFFFFEE5u)
            {
                if (bits is not (8 or 16))
                    return -2;
                value = (address & ~1u) switch
                {
                    0xFFFFFE60u => IPRB,
                    0xFFFFFE62u => VCRA,
                    0xFFFFFE64u => VCRB,
                    0xFFFFFE66u => VCRC,
                    0xFFFFFE68u => VCRD,
                    0xFFFFFEE0u => ICR,
                    0xFFFFFEE2u => IPRA,
                    0xFFFFFEE4u => VCRWDT,
                    _ => 0u
                };
                if (bits == 8)
                    value = (value >> ((address & 1u) == 0 ? 8 : 0)) & 0xFFu;
                return 0;
            }
            // BSC word reads use the low half of the longword register.
            if (bits == 16 && (address & 3u) == 2u)
                address -= 2;
            else if (bits != 32)
                return -2;
            switch (address)
            {
                case 0xFFFFFFE0u: value = BCR1; return 0;
                case 0xFFFFFFE4u: value = BCR2; return 0;
                case 0xFFFFFFE8u: value = WCR; return 0;
                case 0xFFFFFFECu: value = MCR; return 0;
                case 0xFFFFFFF0u:
                    value = RTCSR;
                    refreshFlagRead = (RTCSR & 0x80) != 0;
                    return 0;
                case 0xFFFFFFF4u: value = RTCNT; return 0;
                case 0xFFFFFFF8u: value = RTCOR; return 0;
            }
            return -2;
        }

        public int Write(uint address, int bits, uint value)
        {
            // Unassigned on-chip I/O aperture: no peripheral or writable state.
            if (address >= 0xFFFFFE20u && address <= 0xFFFFFE59u &&
                (bits == 8 || (bits == 16 && (address & 1u) == 0)))
                return 0;
            if (address >= 0xFFFFFE00u && address <= 0xFFFFFE05u)
                return WriteSCI(address, bits, value);
            if (address >= 0xFFFFFF00u && address <= 0xFFFFFF1Fu)
                return WriteDIVU(address, bits, value);
            // Reserved longwords in the DMAC register aperture have no device state.
            if (bits == 32 && (address is 0xFFFFFFA4u or 0xFFFFFFACu or 0xFFFFFFB4u or 0xFFFFFFB8u or 0xFFFFFFBCu))
                return 0;
            if (UserBreak(address, bits)) return 0;
            if (address is 0xFFFFFE71u or 0xFFFFFE72u or >= 0xFFFFFF80u and <= 0xFFFFFFB0u)
                return WriteDMA(address, bits, value);
            if (address >= 0xFFFFFE10u && address <= 0xFFFFFE19u)
                return WriteFRT(address, bits, value);
            if (address >= 0xFFFFFE80u && address <= 0xFFFFFE83u)
                return WriteWDT(address, bits, value);
            if (address == 0xFFFFFE91u && bits == 8)
            {
                byte next = (byte)(value & 0x9F);
                int stopped = next & ~SBYCR;
                SBYCR = next;
                if ((stopped & 4) != 0) ResetFRT();
                if ((stopped & 2) != 0) ResetSCI();
                if ((stopped & 1) != 0) ResetDMA();
                return 0;
            }
            if (address == 0xFFFFFE92u && (bits is 8 or 16))
            {
                // CP is self-clearing; the CPU memory controller purges its cache.
                CCR = (byte)(value & 0xCFu);
                return 0;
            }
            if (address is >= 0xFFFFFE60u and <= 0xFFFFFE69u or >= 0xFFFFFEE0u and <= 0xFFFFFEE5u)
            {
                if (bits is not (8 or 16))
                    return -2;
                uint mask = 0xFFFF;
                value &= 0xFFFF;
                if (bits == 8)
                {
                    int shift = (address & 1u) == 0 ? 8 : 0;
                    mask = 0xFFu << shift;
                    value = (value & 0xFFu) << shift;
                    address &= ~1u;
                }
                switch (address)
                {
                    case 0xFFFFFE60u: IPRB = (ushort)(((IPRB & ~mask) | value) & 0xFF00u); return 0;
                    case 0xFFFFFE62u: VCRA = (ushort)(((VCRA & ~mask) | value) & 0x7F7Fu); return 0;
                    case 0xFFFFFE64u: VCRB = (ushort)(((VCRB & ~mask) | value) & 0x7F7Fu); return 0;
                    case 0xFFFFFE66u: VCRC = (ushort)(((VCRC & ~mask) | value) & 0x7F7Fu); return 0;
                    case 0xFFFFFE68u: VCRD = (ushort)(((VCRD & ~mask) | value) & 0x7F00u); return 0;
                    case 0xFFFFFEE0u: ICR = (ushort)((ICR & 0x8000u) | (((ICR & ~mask) | value) & 0x0101u)); return 0;
                    case 0xFFFFFEE2u: IPRA = (ushort)(((IPRA & ~mask) | value) & 0xFFF0u); return 0;
                    case 0xFFFFFEE4u: VCRWDT = (ushort)(((VCRWDT & ~mask) | value) & 0x7F7Fu); return 0;
                }
            }
            if (bits == 16 && address >= 0xFFFF8000u && address <= 0xFFFFBFFFu)
            {
                // SDRAM mode is placed on the address bus, not in the data word.
                SDRAMMode = (ushort)(address - 0xFFFF8000u);
                return 0;
            }
            if (bits != 32)
                return -2;
            switch (address)
            {
                case 0xFFFFFFE0u:
                    if ((value >> 16) == 0xA55Au)
                        BCR1 = (ushort)((value & 0x1FF7u) | (slave ? 0x8000u : 0u));
                    return 0;
                case 0xFFFFFFE4u:
                    if ((value >> 16) == 0xA55Au)
                        BCR2 = (ushort)(value & 0xFCu);
                    return 0;
                case 0xFFFFFFE8u:
                    if ((value >> 16) == 0xA55Au)
                        WCR = (ushort)value;
                    return 0;
                case 0xFFFFFFECu:
                    if ((value >> 16) == 0xA55Au)
                        MCR = (ushort)(value & 0xFEFCu);
                    return 0;
                case 0xFFFFFFF0u:
                    if ((value >> 16) == 0xA55Au)
                    {
                        if ((RTCSR & 0x38) != (value & 0x38))
                            refreshPhase = 0;
                        uint flag = RTCSR & 0x80u;
                        if (refreshFlagRead && (value & 0x80u) == 0)
                            flag = 0;
                        RTCSR = (byte)(flag | (value & 0x78u));
                        refreshFlagRead = false;
                    }
                    return 0;
                case 0xFFFFFFF4u:
                    if ((value >> 16) == 0xA55Au)
                        RTCNT = (byte)value;
                    return 0;
                case 0xFFFFFFF8u:
                    if ((value >> 16) == 0xA55Au)
                        RTCOR = (byte)value;
                    return 0;
            }
            return -2;
        }

        public int Advance(int cycles, TLB tlb, bool sleeping, bool cpuBusHeld = false)
        {
            if (sleeping && StandbySelected) return 0;
            int divisor = ((RTCSR >> 3) & 7) switch
            {
                1 => 4, 2 => 16, 3 => 64, 4 => 256,
                5 => 1024, 6 => 2048, 7 => 4096, _ => 0
            };
            if (divisor != 0)
            {
                refreshPhase += cycles;
                while (refreshPhase >= divisor)
                {
                    refreshPhase -= divisor;
                    RTCNT = (byte)(RTCNT + 1);
                    if (RTCNT == RTCOR)
                    {
                        RTCNT = 0;
                        RTCSR |= 0x80;
                    }
                }
            }
            if ((SBYCR & 2) == 0) AdvanceSCI(cycles);
            int result = !cpuBusHeld && (SBYCR & 1) == 0 ? AdvanceDMA(cycles, tlb) : 0;
            if (result < 0)
                return result;
            return AdvanceTimers(cycles);
        }

        public void GetInterrupt(ref int level, ref uint vector)
        {
            int priority = (IPRA >> 12) & 15;
            if ((SBYCR & 8) == 0 && priority > level && (DVCR & 3) == 3)
            {
                level = priority;
                vector = VCRDIV;
            }
            priority = (IPRA >> 8) & 15;
            if ((SBYCR & 1) == 0 && priority > level)
            {
                if ((dma0.CHCR & 6) == 6)
                {
                    level = priority;
                    vector = dma0.VCRDMA & 0x7F;
                }
                else if ((dma1.CHCR & 6) == 6)
                {
                    level = priority;
                    vector = dma1.VCRDMA & 0x7F;
                }
            }
            priority = (IPRA >> 4) & 15;
            if (priority > level && ((WTCSR & 0xC0) == 0x80 || (RTCSR & 0xC0) == 0xC0))
            {
                level = priority;
                vector = (uint)((WTCSR & 0xC0) == 0x80 ? VCRWDT >> 8 : VCRWDT & 0x7F);
            }
            if ((SBYCR & 2) == 0) GetSCIInterrupt(ref level, ref vector);
            priority = (IPRB >> 8) & 15;
            int flags = TIER & FTCSR & 0x8E;
            if ((SBYCR & 4) == 0 && priority > level && flags != 0)
            {
                level = priority;
                vector = (uint)((flags & 0x80) != 0 ? VCRC >> 8 : (flags & 0x0C) != 0 ? VCRC & 0x7F : VCRD >> 8);
            }
        }
    }
}
