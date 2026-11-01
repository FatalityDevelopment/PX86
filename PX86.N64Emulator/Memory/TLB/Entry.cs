namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class TLB
    {
        public struct Entry
        {
            public ulong EntryHi;
            public uint EntryLo0;
            public uint EntryLo1;
            public uint PageMask;
            public byte Defined;
        }

        internal struct MapEntry
        {
            public byte* Memory;
            public uint Physical;
            public byte Flags;
            public byte Access;
            public byte Type;
        }

        public readonly Entry[] Entries = new Entry[32];
    }
}
