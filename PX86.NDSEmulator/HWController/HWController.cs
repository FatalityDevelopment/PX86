using PX86.NDSEmulator.Memory;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;
using ARM7Processor = PX86.NDSEmulator.ARM7.ARM7;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class HWController
    {
        public readonly ARM9Processor arm9;
        public readonly ARM7Processor arm7;
        public readonly Cartridge cartridge = new();
        public readonly Controller controller = new();
        public readonly Firmware firmware = new();
        public readonly IPC ipc;
        public readonly SPI spi;
        public readonly PPU ppu;
        public string LastError = string.Empty;

        public HWController(ARM9Processor arm9, ARM7Processor arm7)
        {
            this.arm9 = arm9;
            this.arm7 = arm7;
            ipc = new IPC(arm9.cpuio, arm7.cpuio);
            spi = new SPI(arm7.cpuio, firmware);
            ppu = new PPU(arm9.cpuio, arm7.cpuio, arm9.dmac, arm7.dmac);
            arm9.tlb.Init(arm9, arm7, ipc, spi, cartridge, ppu);
            arm7.tlb.Init(arm9, arm7, ipc, spi, cartridge, ppu);
        }

        public void Reset()
        {
            LastError = string.Empty;
            arm7.wifi.Reset(firmware.Data);
            ipc.Reset();
            spi.Reset();
            cartridge.Reset();
            ppu.Reset();
            arm9.BusStalled = false;
            controller.Reset();
        }

        public int SystemAdvance(int cycles)
        {
            // Cycles are in the 33 MHz peripheral clock domain.
            // The sound channels' memory accesses are a device's (memory watches).
            arm7.tlb.DeviceAccess = true;
            int result = arm7.spu.Advance(cycles);
            arm7.tlb.DeviceAccess = false;
            if (result < 0)
            {
                LastError = $"ARM7 SPU memory access at {arm7.spu.ErrorAddress:X8}";
                return result;
            }

            arm9.timers.Advance(cycles);
            arm7.timers.Advance(cycles);
            spi.Advance(cycles);
            cartridge.Advance(cycles);
            ulong frame = ppu.Frames;
            result = ppu.Advance(cycles, arm9.tlb);
            if (result < 0) { LastError = ppu.CaptureError; return result; }
            bool vblank = ppu.Frames != frame;
            if (vblank) ppu.CaptureVRAM(arm9.tlb);
            result = ppu.geometry.Advance(cycles, vblank);
            if (result < 0)
            {
                LastError = $"ARM9 PC={arm9.Position:X8}: NDS geometry command={ppu.geometry.ErrorCommand:X2} GXSTAT={ppu.geometry.Status:X8} RAM_COUNT={ppu.geometry.RAMCount:X8}; {ppu.geometry.ErrorContext}";
                return result;
            }
            if (vblank) controller.SyncPads();
            controller.Advance(arm9.cpuio, arm7.cpuio);
            arm7.rtc.Advance(cycles, arm7.cpuio);
            arm7.wifi.Advance(cycles);
            arm9.division.Advance(cycles);
            arm9.squareRoot.Advance(cycles);

            // Finish outstanding CPU stores before allowing another bus master
            // to access the geometry FIFO. Peripheral clocks never stop here.
            result = ppu.geometry.DrainCPUWrites();
            if (result < 0)
            {
                LastError = $"ARM9 deferred geometry write: {ppu.geometry.ErrorContext}";
                return result;
            }
            bool arm7Card = (RAM.ARM9_HW_REGS[0x205] & 8) != 0;
            if (!ppu.geometry.CPUWritePending)
            {
                if (ppu.geometry.DMARequest) arm9.dmac.Trigger(7);
                result = arm9.dmac.Advance(cycles, !arm7Card && (cartridge.ROMControl & 0x00800000) != 0, cardWrite: (cartridge.ROMControl & 0x40000000) != 0);
                if (result < 0)
                {
                    LastError = $"ARM9 PC={arm9.Position:X8}: {arm9.dmac.LastError}";
                    if (arm9.tlb.LastAccessWrite && arm9.tlb.LastAccessAddress is >= 0x04000400 and <= 0x040005C8)
                        LastError += $"; GXSTAT={ppu.geometry.Status:X8} {ppu.geometry.ErrorContext}";
                    return result;
                }
            }
            arm9.BusStalled = ppu.geometry.CPUWritePending || arm9.dmac.BusStalled;
            result = arm7.dmac.Advance(cycles, arm7Card && (cartridge.ROMControl & 0x00800000) != 0, cardWrite: (cartridge.ROMControl & 0x40000000) != 0);
            if (result < 0)
            {
                LastError = $"ARM7 PC={arm7.Position:X8}: {arm7.dmac.LastError}";
                return result;
            }
            return 0;
        }
    }
}
