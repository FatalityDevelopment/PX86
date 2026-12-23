using System.Runtime.InteropServices;

namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class TLB
    {
        // The watched RDRAM pages changed (Debugger.MemoryWatches.Apply, emulation thread between
        // slices): pages[i] bit 0 = a read watch covers bytes of RDRAM page i, bit 1 a write watch.
        // Every map entry of an RDRAM page takes its page's bits -- the physical backing (so a
        // remap keeps them) and each alias in the compatibility map and the extended segments.
        // Compiled code reads the flags live, so nothing is recompiled.
        internal void ApplyWatchFlags(byte* pages)
        {
            for (uint page = 0; page < RAM.RDRAMSize >> 12; page++)
                SetWatchFlags(ref physicalTable[page], pages);
            for (int i = 0; i < table.Length; i++)
                SetWatchFlags(ref table[i], pages);
            foreach (ulong key in extendedTable.Keys)
                SetWatchFlags(ref CollectionsMarshal.GetValueRefOrNullRef(extendedTable, key), pages);
        }

        private static void SetWatchFlags(ref MapEntry entry, byte* pages)
        {
            if ((entry.Flags & Valid) == 0 || entry.Physical >= RAM.RDRAMSize)
                return;
            byte bits = pages[entry.Physical >> 12];
            entry.Flags = (byte)((entry.Flags & ~WatchFlags) |
                ((bits & 1) != 0 ? ReadWatched : 0) | ((bits & 2) != 0 ? WriteWatched : 0));
        }
    }
}
