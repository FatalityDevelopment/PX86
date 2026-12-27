using System.Runtime.InteropServices;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2 : IDisposable
    {
        public const int R0 = 0, R1 = 1, R2 = 2, R3 = 3;
        public const int R4 = 4, R5 = 5, R6 = 6, R7 = 7;
        public const int R8 = 8, R9 = 9, R10 = 10, R11 = 11;
        public const int R12 = 12, R13 = 13, R14 = 14, R15 = 15;
        public const int PC = 16, PR = 17, GBR = 18, VBR = 19;
        public const int MACH = 20, MACL = 21, SR = 22;

        private readonly bool slave;

        public SH2(bool slave)
        {
            this.slave = slave;
            tlb = new TLB(slave);
        }

        public readonly TLB tlb;
        private GCHandle registerPin;
        public Register* GPr;
        public RuntimeState* runState;
        public uint Position
        {
            get => unchecked(runState->BaseAddress + (uint)(runState->GlobalIndex * 2));
            set
            {
                ref TLB.MapEntry entry = ref tlb.table[value >> 16];
                int region = entry.region;
                GPr[PC].u32 = value;
                heldLine = -1;
                heldEnd = -2;
                if ((value & 1u) != 0 || region == 0)
                {
                    runState->BaseAddress = value;
                    runState->GlobalIndex = 0;
                    runState->GlobalMaxIndex = -1;
                    return;
                }

                ICache = RegionCaches[region];
                XCache = RegionXCaches[region];
                uint offset = value - entry.vBase;
                execRAM = entry.mem16;
                uint fetchBase = entry.vBase;
                // The data array repeats every 4 KiB inside its mapped page. VDP1 VRAM is mapped as
                // a device, from the start of its area.
                if (region >= 5)
                {
                    offset = value & (uint)(RegionEntries[region] * 2 - 1);
                    fetchBase = value - offset;
                }
                runState->BaseAddress = fetchBase;
                runState->GlobalIndex = (int)(offset >> 1);
                runState->GlobalMaxIndex = RegionEntries[region] - 1;
            }
        }

        public void Dispose()
        {
            ClearICache();
            tlb.Dispose();
            NativeMemory.Free(runState);
            runState = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
        }
    }
}
