using System;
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
        //
        // Invalidate rebuilds the whole map (reset, boot, state load, RDRAM layout).
        // Refresh (MTC0 EntryHi, TLBR, TLBWI/TLBWR) compares each entry's effective
        // mapping with the one the map was built from and remaps only the pages of the
        // entries that changed (and whatever else maps those pages): an ASID write
        // that changes no entry's visibility, which is most of them, touches nothing.

        // The entries (and visibility) the map currently reflects.
        private readonly Entry[] builtEntries = new Entry[32];
        private readonly bool[] builtVisible = new bool[32];
        private bool builtValid;

        public void Invalidate()
        {
            long diagStart = System.Diagnostics.Stopwatch.GetTimestamp(); Diagnostics.CountTlbInvalidate++; // DIAG
            foreach (int index in mappedPages)
                table[index] = default;
            mappedPages.Clear();
            extendedTable.Clear();
            builtValid = false;

            if (cpu.CPr != null)
            {
                byte asid = (byte)cpu.CPr[CPU.EntryHi];
                for (int i = Entries.Length - 1; i >= 0; i--)
                {
                    if (Visible(in Entries[i], asid))
                        MapEntryPages(in Entries[i], 0, ulong.MaxValue);
                }
                RecordBuilt(asid);
            }
            Changed();
            Diagnostics.TlbInvalidateTicks += System.Diagnostics.Stopwatch.GetTimestamp() - diagStart; // DIAG
        }

        public void Refresh()
        {
            if (cpu.CPr == null || !builtValid)
            {
                Invalidate();
                return;
            }
            long diagStart = System.Diagnostics.Stopwatch.GetTimestamp(); Diagnostics.CountTlbRefresh++; // DIAG
            byte asid = (byte)cpu.CPr[CPU.EntryHi];
            uint changed = 0;
            for (int i = 0; i < Entries.Length; i++)
            {
                bool visible = Visible(in Entries[i], asid);
                if (visible != builtVisible[i] || visible && !SameMapping(in Entries[i], in builtEntries[i]))
                    changed |= 1u << i;
            }
            if (changed == 0)
            {
                Diagnostics.TlbRefreshTicks += System.Diagnostics.Stopwatch.GetTimestamp() - diagStart; // DIAG
                return;
            }

            // Unmap every page an old or new mapping of a changed entry covers...
            for (int i = 0; i < Entries.Length; i++)
            {
                if ((changed & (1u << i)) == 0) continue;
                if (builtVisible[i]) ClearEntryPages(in builtEntries[i]);
                if (Visible(in Entries[i], asid)) ClearEntryPages(in Entries[i]);
            }
            // ...then map those pages again from every visible entry, highest index
            // first, so a lower index wins exactly as in the full rebuild.
            for (int i = Entries.Length - 1; i >= 0; i--)
            {
                if (!Visible(in Entries[i], asid)) continue;
                for (int c = 0; c < Entries.Length; c++)
                {
                    if ((changed & (1u << c)) == 0) continue;
                    if (builtVisible[c])
                    {
                        EntryRange(in builtEntries[c], out ulong start, out ulong end);
                        MapEntryPages(in Entries[i], start, end);
                    }
                    if (Visible(in Entries[c], asid))
                    {
                        EntryRange(in Entries[c], out ulong start, out ulong end);
                        MapEntryPages(in Entries[i], start, end);
                    }
                }
            }
            RecordBuilt(asid);
            Changed();
            Diagnostics.TlbRefreshTicks += System.Diagnostics.Stopwatch.GetTimestamp() - diagStart; // DIAG
            if (VerifyRefresh) VerifyAgainstRebuild(); // DIAG
        }

        // DIAG: PX86_N64_TLB_VERIFY=1 compares every incremental refresh with a full rebuild.
        private static readonly bool VerifyRefresh = Environment.GetEnvironmentVariable("PX86_N64_TLB_VERIFY") == "1";
        internal static long VerifyChecks, VerifyMismatches;
        private void VerifyAgainstRebuild()
        {
            var pages = new Dictionary<int, MapEntry>();
            foreach (int index in mappedPages)
                pages[index] = table[index];
            var extended = new Dictionary<ulong, MapEntry>(extendedTable);
            Invalidate();
            VerifyChecks++;
            bool same = pages.Count == mappedPages.Count && extended.Count == extendedTable.Count;
            if (same)
                foreach (var kv in pages)
                    if (!mappedPages.Contains(kv.Key) || !Equal(kv.Value, table[kv.Key])) { same = false; break; }
            if (same)
                foreach (var kv in extended)
                    if (!extendedTable.TryGetValue(kv.Key, out MapEntry e) || !Equal(kv.Value, e)) { same = false; break; }
            if (!same)
                VerifyMismatches++;
        }
        private static bool Equal(in MapEntry a, in MapEntry b) =>
            a.Memory == b.Memory && a.Physical == b.Physical && a.Flags == b.Flags && a.Access == b.Access && a.Type == b.Type;

        private static bool Visible(in Entry entry, byte asid) =>
            entry.Defined != 0 && ((entry.EntryLo0 & entry.EntryLo1 & 1) != 0 || (byte)entry.EntryHi == asid);

        // Equal translations: the ASID only decides visibility, tested separately.
        private static bool SameMapping(in Entry a, in Entry b) =>
            a.PageMask == b.PageMask && (a.EntryHi & ~0xffUL) == (b.EntryHi & ~0xffUL) &&
            a.EntryLo0 == b.EntryLo0 && a.EntryLo1 == b.EntryLo1;

        private void RecordBuilt(byte asid)
        {
            for (int i = 0; i < Entries.Length; i++)
            {
                builtEntries[i] = Entries[i];
                builtVisible[i] = Visible(in Entries[i], asid);
            }
            builtValid = true;
        }

        private void Changed()
        {
            cpu.runState->ExecRAM = null;
            cpu.runState->ExecCache = null;
            Generation++;
            if (Generation == 0) Generation = 1;
        }

        // The virtual range an entry's page pair covers.
        private static void EntryRange(in Entry entry, out ulong start, out ulong end)
        {
            ulong halfSize = ((ulong)(entry.PageMask & 0x01ffe000u) + 0x2000UL) >> 1;
            ulong pairMask = (halfSize << 1) - 1;
            start = (entry.EntryHi & 0xc00000ffffffe000UL) & ~pairMask;
            end = start + (halfSize << 1);
        }

        // Where a virtual page lives in the host map: table[] (the 32-bit compatibility
        // space, kseg0/kseg1 excluded) and/or extendedTable, with each one's access.
        private static void Classify(ulong virtualAddress, out int tableIndex, out bool extended,
            out byte tableAccess, out byte extendedAccess)
        {
            uint low = (uint)virtualAddress;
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
            tableIndex = (compatibility || compatibilityKernel) && (low < 0x80000000 || low >= 0xc0000000)
                ? (int)(low >> 12) : -1;
            tableAccess = low < 0x80000000 ? (byte)(User | Supervisor | Kernel) :
                low < 0xe0000000 ? (byte)(Supervisor | Kernel) : Kernel;
            // An unsigned 64-bit XKUSEG address above 2 GiB is not a
            // sign-extended 32-bit address. It needs a distinct key.
            extended = !compatibility || low >= 0x80000000;
            extendedAccess = (virtualAddress >> 62) switch
            {
                0 => (byte)(User | Supervisor | Kernel),
                1 => (byte)(Supervisor | Kernel),
                _ => Kernel
            };
        }

        private void ClearEntryPages(in Entry entry)
        {
            EntryRange(in entry, out ulong start, out ulong end);
            for (ulong virtualAddress = start; virtualAddress < end; virtualAddress += 0x1000)
            {
                Classify(virtualAddress, out int tableIndex, out bool extended, out _, out _);
                if (tableIndex >= 0 && mappedPages.Remove(tableIndex))
                    table[tableIndex] = default;
                if (extended)
                    extendedTable.Remove(virtualAddress >> 12);
            }
        }

        // Maps the entry's pages that fall in [rangeStart, rangeEnd).
        private void MapEntryPages(in Entry entry, ulong rangeStart, ulong rangeEnd)
        {
            ulong halfSize = ((ulong)(entry.PageMask & 0x01ffe000u) + 0x2000UL) >> 1;
            ulong pairMask = (halfSize << 1) - 1;
            ulong pairBase = (entry.EntryHi & 0xc00000ffffffe000UL) & ~pairMask;
            for (int half = 0; half != 2; half++)
            {
                uint lo = half == 0 ? entry.EntryLo0 : entry.EntryLo1;
                ulong virtualBase = pairBase + (ulong)half * halfSize;
                ulong first = Math.Max(virtualBase, rangeStart);
                ulong last = Math.Min(virtualBase + halfSize, rangeEnd);
                if (first >= last)
                    continue;
                ulong physicalBase = (((ulong)(lo >> 6) << 12) & ~(halfSize - 1));
                byte flags = Present;
                if ((lo & 2) != 0) flags |= Valid;
                if ((lo & 4) != 0) flags |= Dirty;

                for (ulong virtualAddress = first & ~0xfffUL; virtualAddress < last; virtualAddress += 0x1000)
                {
                    ulong physicalAddress = physicalBase + (virtualAddress - virtualBase);
                    MapEntry page = physicalAddress <= 0x1fffffff
                        ? physicalTable[(uint)physicalAddress >> 12] : default;
                    page.Physical = (uint)physicalAddress;
                    page.Flags = flags;
                    Classify(virtualAddress, out int tableIndex, out bool extended,
                        out byte tableAccess, out byte extendedAccess);
                    if (tableIndex >= 0)
                    {
                        page.Access = tableAccess;
                        mappedPages.Add(tableIndex);
                        table[tableIndex] = page;
                    }
                    if (extended)
                    {
                        page.Access = extendedAccess;
                        extendedTable[virtualAddress >> 12] = page;
                    }
                }
            }
        }
    }
}
