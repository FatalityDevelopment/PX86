using System.Runtime.InteropServices;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        public void Init()
        {
            if (registerPin.IsAllocated) return;
            registerPin = GCHandle.Alloc(RAM.ARM7_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            CPSR = (uint*)(GPr + 20);
            banked = CPSR + 1;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            timers = new HWController.Timers(cpuio);
            dmac = new HWController.DMAC(tlb, cpuio, false);
            spu = new HWController.SPU(tlb);
            wifi = new HWController.Wifi(cpuio);
            InitializeExecTable();
            InitICache();
            Reset();
        }

        public void Reset()
        {
            Array.Clear(RAM.ARM7_REGISTERS);
            *runState = default;
            SetStatus(0xD3);
            Position = 0;
            Halted = false;
            cpuio.Reset();
            timers.Reset();
            dmac.Reset();
            rtc.Reset();
            spu.Reset();
            wifi.Reset([]);
            RAM.ARM7_HW_REGS[0x304] = 1;
            tlb.ResetMappings();
            LastError = string.Empty;
            for (int i = 0; i < RegionCaches.Length; i++)
            {
                Array.Clear(RegionCaches[i]);
                Array.Clear(RegionXCaches[i]);
                Array.Clear(DecodedPages[i]);
            }
            CacheCounter = RecacheCounter = 0;
        }
    }
}
