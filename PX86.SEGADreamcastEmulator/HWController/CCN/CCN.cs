namespace PX86.SEGADreamcastEmulator.HWController
{
    // Cache and TLB controller: exception registers, MMU control, cache control.
    public sealed unsafe partial class Ccn
    {
        public static Ccn instance = null!;
        private readonly HWController hw;

        public Ccn(HWController HW)
        {
            hw = HW;
            instance = this;
            storeQueues = hw.sh4.StoreQueues;
        }

        public uint Tea { get => hw.sh4.runState->Tea; set => hw.sh4.runState->Tea = value; }
        // Written by exception and interrupt entry, which the recompiler emits.
        public uint Tra { get => hw.sh4.runState->Tra; set => hw.sh4.runState->Tra = value; }
        public uint Expevt { get => hw.sh4.runState->Expevt; set => hw.sh4.runState->Expevt = value; }
        public uint Intevt { get => hw.sh4.runState->Intevt; set => hw.sh4.runState->Intevt = value; }
        private uint ptel, ttb, ccr, ptea, qacr0, qacr1;
        internal uint pteh, mmucr, basra, basrb;

        public void Reset()
        {
            Array.Clear(storeQueues);
            Array.Clear(OCRAM);
            UnmapAll();
            Array.Clear(utlbAddress); Array.Clear(utlbData); Array.Clear(utlbAssistance);
            Array.Clear(itlbAddress); Array.Clear(itlbData);
            Tra = Expevt = Intevt = Tea = 0;
            pteh = ptel = ttb = mmucr = ccr = ptea = qacr0 = qacr1 = 0;
            Array.Clear(pmcr); Array.Clear(performanceCount); Array.Clear(performanceBase);
            itlbReplace = 0;
            hw.sh4.tlb.SetTranslation(false);
            basra = basrb = 0;
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (address is 0xFF000084 or 0xFF000088)
            {
                value = pmcr[(address - 0xFF000084) >> 2];
                return 0;
            }
            if (bits != 32) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFF000000: value = pteh; break;
                case 0xFF000004: value = ptel; break;
                case 0xFF000008: value = ttb; break;
                case 0xFF00000C: value = Tea; break;
                case 0xFF000010: value = mmucr; break;
                case 0xFF000014: value = basra; break;
                case 0xFF000018: value = basrb; break;
                case 0xFF00001C: value = ccr; break;
                case 0xFF000020: value = Tra; break;
                case 0xFF000024: value = Expevt; break;
                case 0xFF000028: value = Intevt; break;
                case 0xFF000030: value = 0x040205C1u; break; // PVR: SH7750-family product 0x205 (SH7091)
                case 0xFF000034: value = ptea; break;
                case 0xFF000038: value = qacr0; break;
                case 0xFF00003C: value = qacr1; break;
                default: return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            }
            return 0;
        }

        public int Write(uint address, int bits, uint value)
        {
            if (address is 0xFF000084 or 0xFF000088)
            {
                int ch = (int)((address - 0xFF000084) >> 2);
                performanceCount[ch] = PerformanceCount(ch);
                performanceBase[ch] = PerformanceEvents(ch, (ushort)value);
                // CLR (bit 13) zeroes the counter; it reads back 0.
                if ((value & 0x2000u) != 0) performanceCount[ch] = 0;
                pmcr[ch] = (ushort)(value & ~0x2000u);
                return 0;
            }
            if (bits != 32 && !(bits == 8 && address is 0xFF000014 or 0xFF000018))
                return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFF000000:
                {
                    // A new ASID changes what every page maps to.
                    bool space = ((pteh ^ value) & 0xFFu) != 0;
                    pteh = value & 0xFFFFFCFFu;
                    if (space)
                    {
                        UnmapAll();
                        MappingChanged();
                    }
                    break;
                }
                case 0xFF000004: ptel = value & 0x1FFFFDFFu; break;
                case 0xFF000008: ttb = value; break;
                case 0xFF00000C: Tea = value; break;
                case 0xFF000010:
                    UnmapAll();
                    // TI (bit 2) invalidates every TLB entry and reads back as 0.
                    if ((value & 4u) != 0)
                    {
                        for (int i = 0; i < 64; i++) utlbAddress[i] &= ~0x100u;
                        for (int i = 0; i < 4; i++) itlbAddress[i] &= ~0x100u;
                    }
                    mmucr = value & 0xFCFCFF05u & ~4u;
                    // AT switches the page table between translated and physical.
                    hw.sh4.tlb.SetTranslation((mmucr & 1u) != 0);
                    hw.sh4.Position = hw.sh4.Position;
                    break;
                case 0xFF000014: basra = value & 0xFF; break;
                case 0xFF000018: basrb = value & 0xFF; break;
                case 0xFF00001C:
                    // ICI/OCI (bits 11, 3) invalidate caches and read back 0. No cache is modelled.
                    ccr = value & 0x89AFu & ~0x808u;
                    break;
                case 0xFF000020: Tra = value & 0x3FCu; break;
                case 0xFF000024: Expevt = value & 0xFFFu; break;
                case 0xFF000028: Intevt = value & 0xFFFu; break;
                case 0xFF000034: ptea = value & 0xFu; break;
                case 0xFF000038: qacr0 = value & 0x1Cu; break;
                case 0xFF00003C: qacr1 = value & 0x1Cu; break;
                default: return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            }
            return 0;
        }
    }
}
