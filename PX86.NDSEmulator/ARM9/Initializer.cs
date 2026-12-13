using System.Runtime.InteropServices;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.ARM9
{
    public unsafe partial class ARM9
    {
        public void Init()
        {
            if (registerPin.IsAllocated) return;
            registerPin = GCHandle.Alloc(RAM.ARM9_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            CPSR = (uint*)(GPr + 20);
            banked = CPSR + 1;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            timers = new HWController.Timers(cpuio);
            dmac = new HWController.DMAC(tlb, cpuio, true);
            InitializeExecTable();
            InitICache();
            Reset();
        }

        public void Reset()
        {
            Array.Clear(RAM.ARM9_REGISTERS);
            *runState = default;
            SetStatus(0xD3);
            Position = 0xFFFF0000u;
            Halted = BusStalled = false;
            cpuio.Reset();
            timers.Reset();
            dmac.Reset();
            division.Reset();
            squareRoot.Reset();
            CP15Control = 0x2078;
            CP15DTCM = CP15ITCM = 0x06;
            CP15DataCache = CP15InstructionCache = CP15WriteBuffer = 0;
            CP15DataPermissions = CP15InstructionPermissions = 0;
            CP15DataLockdown = CP15InstructionLockdown = 0;
            Array.Clear(CP15Regions);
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
