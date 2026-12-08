using System.Runtime.InteropServices;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Memory
{
    public unsafe partial class TLB : IDisposable
    {
        public const int RAM_TYPE_UNCACHED = -1;
        public const int RAM_TYPE_CACHED = 0;
        public const int RAM_TYPE_HW = 4;
        public const int RAM_TYPE_ROM = 14;
        private readonly List<GCHandle> pins = new();
        public TLB()
        {
            table = new MapEntry[1 << 20];
            tableHandles = new MapEntry2[1 << 20];
            Initialize_CPU_Table();
        }

        public int TranslateAddress(uint vAddr, ref uint bAddr, ref uint pAddr, ref uint[] mem32)
        {
            ref MapEntry e = ref table[vAddr >> 12];
            pAddr = vAddr - e.vBase;
            if ((vAddr & 3) != 0 || pAddr >= e.size || e.ramType == RAM_TYPE_HW)
                return Processor.EXC_AddrError_LoadFetch;
            uint[] backing = tableHandles[vAddr >> 12].backing32;
            if (backing != RAM.MainRAM && backing != RAM.ROM0)
                return Processor.EXC_AddrError_LoadFetch;
            bAddr = e.vBase;
            mem32 = backing;
            return 0;
        }

        public void Dispose()
        {
            foreach (GCHandle pin in pins) pin.Free();
            pins.Clear();
        }
    }
}
