namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        // The decoded cache a compile works on, as the IOP's compile works on one region's
        // ICacheEntry[]: index i is entry i of the window, and every index bound in the
        // scanner and builder is (uint)i < (uint)Length. The window is a run of one
        // region's cache (CPU.RDRAMICache / SPICache) under one virtual mapping -- the
        // whole region under KSEG0/KSEG1, one page under the TLB -- so index i is region
        // entry RegionStart + i, memory word Words[i], and virtual index BaseIndex + i.
        // Owner lists and write invalidation use region indices (RegionStart + i).
        internal sealed class ICacheView
        {
            public VR4300.ICacheEntry* Ptr;
            public int Length;
            public uint* Words;
            public ulong BaseIndex;
            public VR4300.ICacheEntry* Region;
            public int RegionLength;
            public int RegionStart;
            // The physical page of the instruction the window was selected for.
            public uint PhysicalPage;

            public ref VR4300.ICacheEntry this[int index] => ref Ptr[index];

            // The virtual address of index i (sign-extended VR4300 address bits).
            public ulong Address(int index) => (BaseIndex + (ulong)(long)index) << 2;

            // The window index of a virtual instruction index; outside the window when
            // it is not under this mapping.
            public long IndexOf(ulong virtualIndex) => (long)(virtualIndex - BaseIndex);
        }
    }
}
