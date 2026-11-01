namespace PX86.PS2Emulator.EE
{
    public partial class EE
    {
        private struct EETLBEntry
        {
            public uint PageMask;
            public uint EntryHi;
            public uint EntryLo0;
            public uint EntryLo1;
        }
        private EETLBEntry[] TLB = new EETLBEntry[48];
        public uint[] dumpTLBTable()
        {
            uint[] ret = new uint[(TLB.Length * 4)];

            int index = 0;
            for (int i = 0; i < TLB.Length; i++)
            {
                ret[index + 0] = TLB[i].PageMask;
                ret[index + 1] = TLB[i].EntryHi;
                ret[index + 2] = TLB[i].EntryLo0;
                ret[index + 3] = TLB[i].EntryLo1;

                index += 4;
            }

            return ret;
        }
        private static uint GetVPN2(uint entryHi, uint pageMask)
        {
            // Simplified EE/MIPS VPN2 compare using masked virtual page number.
            // Good practical behavior for BIOS/kernel TLB setup.
            uint mask = ~(pageMask | 0x1FFFu);
            return entryHi & mask;
        }

        private static byte GetASID(uint entryHi)
        {
            return (byte)(entryHi & 0xFF);
        }

        private static bool GetGlobal(uint entryLo0, uint entryLo1)
        {
            return ((entryLo0 & 1) != 0) && ((entryLo1 & 1) != 0);
        }

        private int ProbeTLB(uint entryHi)
        {
            byte asid = GetASID(entryHi);

            for (int i = 0; i < TLB.Length; i++)
            {
                uint pm = TLB[i].PageMask;
                uint probeVpn2 = GetVPN2(entryHi, pm);
                uint tlbVpn2 = GetVPN2(TLB[i].EntryHi, pm);

                if (probeVpn2 != tlbVpn2)
                    continue;

                if (!GetGlobal(TLB[i].EntryLo0, TLB[i].EntryLo1))
                {
                    if (asid != GetASID(TLB[i].EntryHi))
                        continue;
                }

                return i;
            }

            return -1;
        }

    }
}
