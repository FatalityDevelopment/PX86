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
            (uint Start, uint Size, uint[] Backing, int Type, uint BusOffset)[] regions =
            [
                (0x00000000, RAM.SIZE_MAIN_RAM, RAM.MAIN_RAM, RAM_TYPE_CACHED, 0),
                (0xFFF00000, 0x00100000, RAM.IPL, RAM_TYPE_CACHED, 0),
                (0x0C000000, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_HW, 0),
                (0x08000000, 0x04000000, RAM.EFB_COLOR, RAM_TYPE_HW, 0x08000000),
                (0xE0000000, RAM.SIZE_LOCKED_CACHE, RAM.LOCKED_CACHE, RAM_TYPE_CACHED, 0)
            ];

            for (int region = 0; region < regions.Length; region++)
            {
                var mapping = regions[region];
                GCHandle handle = GCHandle.Alloc(mapping.Backing, GCHandleType.Pinned);
                tableHandles[region].backing32 = mapping.Backing;
                tableHandles[region].handle = handle;

                MapEntry entry = new MapEntry
                {
                    vBase = mapping.Start - mapping.BusOffset,
                    hostBias = (long)handle.AddrOfPinnedObject() - (mapping.Start - mapping.BusOffset),
                    pBase = mapping.Start - mapping.BusOffset,
                    ramType = (short)mapping.Type,
                    mem32 = (uint*)handle.AddrOfPinnedObject(),
                    flags = mapping.Backing == RAM.IPL ? 5u : 1u,
                    backingIndex = (short)region
                };

                ulong end = (ulong)mapping.Start + mapping.Size;
                for (ulong address = mapping.Start; address < end; address += 0x1000)
                    physicalTable[address >> 12] = entry;
            }
        }
    }
}
