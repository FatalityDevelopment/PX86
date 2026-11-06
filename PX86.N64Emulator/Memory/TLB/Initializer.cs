namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class TLB
    {
        // Construct physical backing mappings once; all guest translation goes through
        // table[] or extendedTable, never by searching Entries[] during a memory access.
        private void MapPhysical(uint start, uint size, byte* backing, byte type, uint mirrorMask = uint.MaxValue)
        {
            ulong end = (ulong)start + size;
            for (ulong address = start; address < end; address += 0x1000)
            {
                ref MapEntry page = ref physicalTable[(uint)address >> 12];
                page.Physical = (uint)address;
                page.Memory = backing == null ? null : backing + (((uint)address - start) & mirrorMask);
                page.Type = type;
                page.Flags = Valid | Dirty;
            }
        }

        private void MapRegion(uint start, uint size, uint physicalStart, byte access)
        {
            ulong end = (ulong)start + size;
            for (ulong address = start; address < end; address += 0x1000)
            {
                uint physical = physicalStart + (uint)(address - start);
                MapEntry page = physicalTable[physical >> 12];
                page.Physical = physical;
                page.Access = access;
                page.Flags = Present | Valid | Dirty;
                table[(uint)address >> 12] = page;
            }
        }

        private void InitializeTable()
        {
            MapPhysical(0x00000000, RAM.InstalledRDRAMSize, RAM.RDRAMPtr, BackingRAM);
            MapPhysical(0x04000000, RAM.SPMemorySize, RAM.SPDMEMPtr, BackingSP);
            MapPhysical(0x04001000, RAM.SPMemorySize, RAM.SPIMEMPtr, BackingSP);
            MapPhysical(0x08000000, 0x08000000, bus.SavePtr, BackingSRAM, 0x7fff);
            MapPhysical(0x10000000, (uint)bus.cartridge.ROM.Length, bus.ROMPtr, BackingROM);
            MapPhysical(0x1fc00000, 0x1000, bus.pif.Memory, BackingPIF);

            // Direct-mapped kernel segments: never overlaid by guest TLB writes.
            MapRegion(0x80000000, 0x20000000, 0, Kernel);
            MapRegion(0xA0000000, 0x20000000, 0, Kernel);
        }

        // Called only when a console cold-starts with a different Expansion Pak setting.
        // The RDRAM backing remains 8 MiB because Vulkan imports that fixed allocation.
        public void ConfigureRDRAM()
        {
            for (uint physical = 0; physical < RAM.RDRAMSize; physical += 0x1000)
            {
                bool installed = physical < RAM.InstalledRDRAMSize;
                bool direct = installed && !bus.rdram.CalibrationPending;
                ref MapEntry backing = ref physicalTable[physical >> 12];
                backing.Physical = physical;
                backing.Memory = direct ? RAM.RDRAMPtr + physical : null;
                backing.Type = direct ? BackingRAM : Hardware;
                backing.Flags = Valid | Dirty;

                MapEntry kernelPage = backing;
                kernelPage.Flags |= Present;
                kernelPage.Access = Kernel;
                table[(0x80000000u + physical) >> 12] = kernelPage;
                table[(0xa0000000u + physical) >> 12] = kernelPage;
            }

            // Guest TLB mappings may point into the expansion area too.
            // Rebuild them from the current physical page table outside the hot path.
            Invalidate();
        }

        // Guest TLB writes, ASID changes and reset update the host's indexed page map.
        // These loops are intentionally NOT in Translate() or the CPU execution path.
        public void Invalidate()
        {
            foreach (int index in mappedPages)
                table[index] = default;
            mappedPages.Clear();
            extendedTable.Clear();

            if (cpu.CPr != null)
            {
                byte asid = (byte)cpu.CPr[CPU.EntryHi];
                for (int i = Entries.Length - 1; i >= 0; i--)
                {
                    ref Entry entry = ref Entries[i];
                    if (entry.Defined == 0) continue;
                    if ((entry.EntryLo0 & entry.EntryLo1 & 1) == 0 && (byte)entry.EntryHi != asid)
                        continue;

                    ulong halfSize = ((ulong)(entry.PageMask & 0x01ffe000u) + 0x2000UL) >> 1;
                    ulong pairMask = (halfSize << 1) - 1;
                    ulong pairBase = (entry.EntryHi & 0xc00000ffffffe000UL) & ~pairMask;
                    for (int half = 0; half != 2; half++)
                    {
                        uint lo = half == 0 ? entry.EntryLo0 : entry.EntryLo1;
                        ulong virtualBase = pairBase + (ulong)half * halfSize;
                        ulong physicalBase = (((ulong)(lo >> 6) << 12) & ~(halfSize - 1));
                        byte flags = Present;
                        if ((lo & 2) != 0) flags |= Valid;
                        if ((lo & 4) != 0) flags |= Dirty;

                        for (ulong offset = 0; offset < halfSize; offset += 0x1000)
                        {
                            ulong virtualAddress = virtualBase + offset;
                            ulong physicalAddress = physicalBase + offset;
                            uint low = (uint)virtualAddress;
                            MapEntry page = physicalAddress <= 0x1fffffff
                                ? physicalTable[(uint)physicalAddress >> 12] : default;
                            page.Physical = (uint)physicalAddress;
                            page.Flags = flags;

                            // The low 32-bit compatibility address space has its own
                            // direct lookup table; high regions use sparse page indexes.
                            bool compatibility = (virtualAddress >> 32) == 0 &&
                                (virtualAddress & 0xc000000000000000UL) == 0;
                            // EntryHi stores region/VPN2, not the sign-extension of
                            // the 32-bit kernel VA. Its region-3 FF:xxxxxxxx pages
                            // are accessed by the CPU at FFFFFFFFC0000000+
                            // (cksseg/ckseg3), which uses table[] in Translate().
                            bool compatibilityKernel =
                                (virtualAddress & 0xffffffff00000000UL) == 0xc00000ff00000000UL &&
                                low >= 0xc0000000;
                            if ((compatibility || compatibilityKernel) &&
                                (low < 0x80000000 || low >= 0xc0000000))
                            {
                                page.Access = low < 0x80000000 ? (byte)(User | Supervisor | Kernel) :
                                    low < 0xe0000000 ? (byte)(Supervisor | Kernel) : Kernel;
                                int index = (int)(low >> 12);
                                if ((table[index].Flags & Present) == 0)
                                    mappedPages.Add(index);
                                table[index] = page;
                            }

                            // An unsigned 64-bit XKUSEG address above 2 GiB is not a
                            // sign-extended 32-bit address. It needs a distinct key.
                            if (!compatibility || low >= 0x80000000)
                            {
                                page.Access = (virtualAddress >> 62) switch
                                {
                                    0 => (byte)(User | Supervisor | Kernel),
                                    1 => (byte)(Supervisor | Kernel),
                                    _ => Kernel
                                };
                                extendedTable[virtualAddress >> 12] = page;
                            }
                        }
                    }
                }
            }
            cpu.runState->ExecRAM = null;
            cpu.runState->ExecCache = null;
            Generation++;
            if (Generation == 0) Generation = 1;
        }
    }
}
