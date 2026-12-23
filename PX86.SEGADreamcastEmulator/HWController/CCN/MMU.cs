using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // SH4 MMU (MMUCR.AT = 1): U0/P0 and P3 translate through the 64-entry UTLB;
    // P1, P2 and P4 are untranslated and privileged-only. The ITLB is filled from
    // the UTLB on instruction fetches (hardware reload), so an instruction TLB miss
    // is a UTLB miss.
    public sealed unsafe partial class Ccn
    {
        // UTLB/ITLB: kept for LDTLB and array access; translation needs MMUCR.AT.
        private readonly uint[] utlbAddress = new uint[64];
        private readonly uint[] utlbData = new uint[64];
        private readonly uint[] utlbAssistance = new uint[64];
        private readonly uint[] itlbAddress = new uint[4];
        private readonly uint[] itlbData = new uint[4];

        // AccessStoreQueue: a store queue flush, looked up by its 0xE0000000-area address.
        public const int AccessRead = 0, AccessWrite = 1, AccessFetch = 2, AccessPeek = 3, AccessStoreQueue = 4;
        private int itlbReplace;
        // The UTLB entry that last matched, by page: a place to look first, never a result.
        private readonly byte[] utlbHint = new byte[1024];

        // Offset mask of an entry's page: 1 KB, 4 KB, 64 KB or 1 MB.
        internal static uint PageMask(uint data) =>
            (((data >> 6) & 2u) | ((data >> 4) & 1u)) switch { 0 => 0x3FFu, 1 => 0xFFFu, 2 => 0xFFFFu, _ => 0xFFFFFu };

        // The page of an access Translate just resolved, for emitted code.
        internal void MapPage(uint address, uint physical, uint pageMask, bool store)
        {
            if (pageMask >= 0xFFFu)
                SH4.JITx86.MapPage(hw.sh4, utlbHint[(address >> 12) & 1023], address, physical, store);
        }

        internal void GetMapping(int entry, out uint address, out uint physical, out uint size)
        {
            uint mask = PageMask(utlbData[entry]);
            address = utlbAddress[entry] & 0xFFFFFC00u & ~mask;
            physical = utlbData[entry] & 0x1FFFFC00u & ~mask;
            size = mask + 1;
        }

        private void Unmap(int entry) => SH4.JITx86.UnmapEntry(entry, utlbAddress[entry], utlbData[entry]);

        // Any entry may have changed its meaning: the address space, or what AT, SV or TI say.
        private void UnmapAll()
        {
            for (int n = 0; n < 64; n++) Unmap(n);
        }

        // The UTLB changed. Code in a mapped page finds its page again; any other goes on, after
        // the block that is running (it may hold addresses it resolved before).
        private void MappingChanged()
        {
            if ((mmucr & 1u) == 0) return;
            if (hw.sh4.runState->BaseAddress - 0x80000000u >= 0x40000000u) hw.sh4.Position = hw.sh4.Position;
            else hw.sh4.runState->ChainStop = true;
        }

        // Physical address for an access, or an SH4 exception result. pageMask is the
        // offset mask of the translated page (0: untranslated, contiguous). AccessPeek
        // looks up without side effects or exceptions state (debugger).
        internal int Translate(uint address, int access, out uint physical, out uint pageMask)
        {
            physical = address;
            pageMask = 0;
            bool privileged = access == AccessPeek || (hw.sh4.GPr[SH4Processor.SR].u32 & SH4Processor.SR_MD) != 0;
            if (access == AccessStoreQueue)
            {
                if (!privileged && (mmucr & 0x200u) != 0)
                {
                    Tea = address;
                    return SH4Processor.EXC_ADDRESS_WRITE;
                }
                access = AccessWrite;
            }
            else if (address >= 0x80000000u && (address < 0xC0000000u || address >= 0xE0000000u))
            {
                if (privileged) return 0;
                // User mode reaches only the store queues (MMUCR.SQMD = 0) above U0.
                if ((address & 0xFC000000u) == 0xE0000000u && (mmucr & 0x200u) == 0 && access != AccessFetch) return 0;
                Tea = address;
                return access == AccessWrite ? SH4Processor.EXC_ADDRESS_WRITE : SH4Processor.EXC_ADDRESS_READ;
            }
            uint asid = pteh & 0xFFu;
            bool anyAsid = (mmucr & 0x100u) != 0 && privileged;   // SV: privileged accesses ignore the ASID
            ref byte hint = ref utlbHint[(address >> 12) & 1023];
            // The hinted entry, then all of them in order.
            for (int k = -1; k < 64; k++)
            {
                int n = k < 0 ? hint : k;
                uint tag = utlbAddress[n];
                if ((tag & 0x100u) == 0) continue;
                uint data = utlbData[n];
                uint mask = PageMask(data);
                if (((tag ^ address) & ~mask & 0xFFFFFC00u) != 0) continue;
                if ((data & 2u) == 0 && !anyAsid && (tag & 0xFFu) != asid) continue;
                physical = (data & 0x1FFFFC00u & ~mask) | (address & mask);
                pageMask = mask;
                if (access == AccessPeek) return 0;
                hint = (byte)n;

                uint pr = (data >> 5) & 3u;
                uint fault = 0;
                if (access == AccessFetch)
                {
                    if (!privileged && pr < 2) fault = SH4Processor.EXPEVT_TLB_PROTECT_READ;
                    else
                    {
                        // Hardware ITLB reload: VPN/ASID/V and PPN/SZ/PR(user bit)/C/SH.
                        int slot = itlbReplace;
                        itlbReplace = (itlbReplace + 1) & 3;
                        itlbAddress[slot] = tag & 0xFFFFFDFFu;
                        itlbData[slot] = data & 0x1FFFFDDAu;
                    }
                }
                else if (!privileged && pr < 2 || access == AccessWrite && (pr & 1u) == 0)
                    fault = access == AccessWrite ? SH4Processor.EXPEVT_TLB_PROTECT_WRITE : SH4Processor.EXPEVT_TLB_PROTECT_READ;
                else if (access == AccessWrite && (data & 4u) == 0)
                    fault = SH4Processor.EXPEVT_INITIAL_PAGE_WRITE;
                if (fault == 0) return 0;
                Tea = address;
                pteh = (address & 0xFFFFFC00u) | asid;
                return SH4Processor.ExceptionCode - (int)fault;
            }
            if (access == AccessPeek) return SH4Processor.HardwareUnavailable;
            Tea = address;
            pteh = (address & 0xFFFFFC00u) | asid;
            return SH4Processor.ExceptionCode - (int)(access == AccessWrite ? SH4Processor.EXPEVT_TLB_MISS_WRITE : SH4Processor.EXPEVT_TLB_MISS_READ);
        }

        public void LoadTLB()
        {
            // UTLB[URC] = VPN, D, V, ASID from PTEH/PTEL; the data array takes PTEL whole.
            int urc = (int)((mmucr >> 10) & 63);
            Unmap(urc);
            // Two entries for one page are an error on the hardware (a multiple hit): the one
            // loaded last is the page's.
            uint size = PageMask(ptel);
            for (int n = 0; n < 64; n++)
            {
                uint tag = utlbAddress[n];
                if (n == urc || (tag & 0x100u) == 0 || ((tag ^ pteh) & 0xFFFFFC00u & ~(PageMask(utlbData[n]) | size)) != 0) continue;
                if (((utlbData[n] | ptel) & 2u) == 0 && ((tag ^ pteh) & 0xFFu) != 0) continue;
                Unmap(n);
                utlbAddress[n] = tag & ~0x100u;
            }
            utlbAddress[urc] = (pteh & 0xFFFFFC00u) | ((ptel & 4u) << 7) | (ptel & 0x100u) | (pteh & 0xFF);
            utlbData[urc] = ptel;
            utlbAssistance[urc] = ptea;
            // URC picks the entry to replace: it moves on with every replacement (the hardware
            // counts accesses, which nothing can tell apart) and wraps at URB when that is set.
            uint next = (uint)(urc + 1) & 63u, urb = (mmucr >> 18) & 63u;
            if (urb != 0 && next >= urb) next = 0;
            mmucr = (mmucr & ~0xFC00u) | next << 10;
            if (hw.sh4.runState->BaseAddress - 0x80000000u >= 0x40000000u) MappingChanged();
        }

        // Cache and TLB arrays.
        // No cache is modelled: address arrays read 0, data arrays read 0, writes are dropped.
        public int ReadArray(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            switch (address >> 24)
            {
                case 0xF0: case 0xF1: case 0xF4: case 0xF5: return 0;
                case 0xF2: value = itlbAddress[(address >> 8) & 3]; return 0;
                case 0xF3: value = itlbData[(address >> 8) & 3]; return 0;
                case 0xF6: value = utlbAddress[(address >> 8) & 63]; return 0;
                case 0xF7:
                    value = (address & 0x800000u) == 0 ? utlbData[(address >> 8) & 63] : utlbAssistance[(address >> 8) & 63];
                    return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteArray(uint address, int bits, uint value)
        {
            if (bits != 32) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            switch (address >> 24)
            {
                case 0xF0: case 0xF1: case 0xF4: case 0xF5: return 0;
                case 0xF2: itlbAddress[(address >> 8) & 3] = value & 0xFFFFFDFFu; return 0;
                case 0xF3: itlbData[(address >> 8) & 3] = value; return 0;
                case 0xF6:
                    if ((address & 0x80u) != 0)
                    {
                        UnmapAll();
                        // Associative write: every entry matching VPN (and ASID unless
                        // shared) takes the new D and V bits, in the UTLB and the ITLB.
                        uint vpn = value & 0xFFFFFC00u, asid = value & 0xFFu;
                        for (int n = 0; n < 64; n++)
                        {
                            uint data = utlbData[n];
                            uint mask = PageMask(data);
                            if ((utlbAddress[n] & 0x100u) == 0 || ((utlbAddress[n] ^ vpn) & ~mask & 0xFFFFFC00u) != 0) continue;
                            if ((data & 2u) == 0 && (utlbAddress[n] & 0xFFu) != asid) continue;
                            utlbAddress[n] = (utlbAddress[n] & ~0x300u) | (value & 0x300u);
                            utlbData[n] = (data & ~0x104u) | (value & 0x100u) | ((value >> 7) & 4u);
                        }
                        for (int n = 0; n < 4; n++)
                        {
                            uint data = itlbData[n];
                            uint mask = PageMask(data);
                            if ((itlbAddress[n] & 0x100u) == 0 || ((itlbAddress[n] ^ vpn) & ~mask & 0xFFFFFC00u) != 0) continue;
                            if ((data & 2u) == 0 && (itlbAddress[n] & 0xFFu) != asid) continue;
                            itlbAddress[n] = (itlbAddress[n] & ~0x100u) | (value & 0x100u);
                        }
                    }
                    else
                    {
                        Unmap((int)(address >> 8) & 63);
                        utlbAddress[(address >> 8) & 63] = value;
                    }
                    MappingChanged();
                    return 0;
                case 0xF7:
                    if ((address & 0x800000u) == 0)
                    {
                        Unmap((int)(address >> 8) & 63);
                        utlbData[(address >> 8) & 63] = value;
                    }
                    else utlbAssistance[(address >> 8) & 63] = value & 0xFu;
                    MappingChanged();
                    return 0;
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
    }
}
