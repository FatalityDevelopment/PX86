using System.Runtime.InteropServices;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        public void InitializeDSPTable()
        {
            (uint Start, bool Instruction, int Type, uint Flags)[] regions =
            [
                (0x0000, true, RAM_TYPE_CACHED, 1),
                (0x8000, true, RAM_TYPE_CACHED, 5),
                (0x0000, false, RAM_TYPE_UNCACHED, 1),
                (0x1000, false, RAM_TYPE_UNCACHED, 5),
                (0xFF00, false, RAM_TYPE_HW, 1)
            ];
            for (int region = 0; region < regions.Length; region++)
            {
                var mapping = regions[region];
                ushort[] backing = dspBackings[region];
                dspHandles[region] = GCHandle.Alloc(backing, GCHandleType.Pinned);
                MapEntry entry = new()
                {
                    vBase = mapping.Start,
                    pBase = mapping.Start,
                    ramType = (short)mapping.Type,
                    mem16 = (ushort*)dspHandles[region].AddrOfPinnedObject(),
                    flags = mapping.Flags,
                    backingIndex = (short)region
                };
                MapEntry[] pages = mapping.Instruction ? dspInstructionTable : dspDataTable;
                for (uint address = mapping.Start; address < mapping.Start + (uint)backing.Length; address += 256)
                    pages[address >> 8] = entry;
            }
        }

        public void InitializeTable()
        {
            // Register the physical backing views once. The access path selects
            // a map entry by page index rather than testing address ranges.
            hardwareRegistersPin = GCHandle.Alloc(RAM.HW_REGS, GCHandleType.Pinned);
            MapPhysicalPages();
        }

        // At Init(), and at a launch once the tables are empty.
        internal void MapPhysicalPages()
        {
            (uint Start, uint Size, nint Backing, uint BackingBytes, int Type, uint BusOffset)[] regions =
            [
                (0x00000000, RAM.SIZE_MAIN_RAM, (nint)RAM.MAIN_RAM, RAM.SIZE_MAIN_RAM, RAM_TYPE_CACHED, 0),
                (0xFFF00000, 0x00100000, (nint)RAM.IPL, RAM.SIZE_IPL, RAM_TYPE_CACHED, 0),
                (0x0C000000, RAM.SIZE_HW_REGS, hardwareRegistersPin.AddrOfPinnedObject(), RAM.SIZE_HW_REGS, RAM_TYPE_HW, 0),
                (0x08000000, 0x04000000, (nint)RAM.EFB_COLOR, RAM.SIZE_EFB_PLANE, RAM_TYPE_HW, 0x08000000),
                (0xE0000000, RAM.SIZE_LOCKED_CACHE, (nint)RAM.LOCKED_CACHE, RAM.SIZE_LOCKED_CACHE, RAM_TYPE_CACHED, 0)
            ];

            for (int region = 0; region < regions.Length; region++)
            {
                var mapping = regions[region];
                tableHandles[region].backing32 = (uint*)mapping.Backing;
                tableHandles[region].words = mapping.BackingBytes / 4;
                tableHandles[region].pBase = mapping.Start - mapping.BusOffset;
                physicalRanges[region] = (mapping.Start >> 12, (mapping.Size + 0xFFF) >> 12);

                MapEntry entry = new MapEntry
                {
                    vBase = mapping.Start - mapping.BusOffset,
                    hostBias = (long)mapping.Backing - (mapping.Start - mapping.BusOffset),
                    pBase = mapping.Start - mapping.BusOffset,
                    ramType = (short)mapping.Type,
                    mem32 = (uint*)mapping.Backing,
                    flags = mapping.Backing == (nint)RAM.IPL ? 5u : 1u,
                    backingIndex = (short)region
                };

                MapEntry read = entry, write = entry;
                if (entry.ramType == RAM_TYPE_HW)
                {
                    read.flags |= FLAG_SLOW;
                    write.flags |= FLAG_SLOW;
                }
                read.flags &= ~4u;
                ulong end = (ulong)mapping.Start + mapping.Size;
                for (ulong address = mapping.Start; address < end; address += 0x1000)
                {
                    physicalReadTable[address >> 12] = read;
                    physicalWriteTable[address >> 12] = write;
                }
            }
        }
    }
}
