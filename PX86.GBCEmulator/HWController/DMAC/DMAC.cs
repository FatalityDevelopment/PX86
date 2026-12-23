using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        private readonly Bus bus;
        private int oamSource, oamIndex, oamClock;
        private int source, destination, blocks, blockBytes, videoClock;
        private bool hblank;
        public bool OAMActive { get; private set; }
        public bool CPUBlocked => blockBytes > 0;

        public DMAC(Bus memory) { bus = memory; }

        public void Reset()
        {
            OAMActive = hblank = false;
            oamClock = oamIndex = blocks = blockBytes = videoClock = 0;
        }

        public void StartOAM(byte page)
        {
            oamSource = page << 8;
            oamIndex = 0;
            oamClock = -4;
            OAMActive = true;
        }

        public bool BlocksCPUAddress(ushort address)
        {
            if (!OAMActive || address >= 0xFF80)
                return false;
            if (!bus.ColorHardware)
                return true;
            if (address >= 0xFE00 && address < 0xFEA0)
                return true;
            bool sourceCartridge = oamSource < 0x8000 || oamSource is >= 0xA000 and < 0xC000;
            bool addressCartridge = address < 0x8000 || address is >= 0xA000 and < 0xC000;
            return sourceCartridge ? addressCartridge : address is >= 0xC000 and < 0xFE00;
        }

        public void TickCPU()
        {
            if (!OAMActive || ++oamClock < 4)
                return;
            oamClock = 0;
            byte value = bus.Read((ushort)(oamSource + oamIndex), true);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(bus, oamSource + oamIndex, Debugger.MemoryWatches.Oam, oamIndex, value);
            bus.ram.OAM[oamIndex] = value;
            bus.ppu.RecordWrite(0x4000 + oamIndex, value);
            if (++oamIndex == 160)
                OAMActive = false;
        }

        public void StartHDMA(byte control)
        {
            if (hblank && blocks > 0)
            {
                if ((control & 0x80) == 0)
                    hblank = false;
                return;
            }
            source = (bus.Registers[0x51] << 8) | (bus.Registers[0x52] & 0xF0);
            destination = ((bus.Registers[0x53] & 31) << 8) | (bus.Registers[0x54] & 0xF0);
            blocks = (control & 127) + 1;
            hblank = (control & 128) != 0 && (bus.Registers[0x40] & 128) != 0;
            blockBytes = hblank && bus.ppu.Mode != 0 ? 0 : 16;
            videoClock = 0;
        }

        public byte ReadHDMA() => (byte)((blocks == 0 ? 0x7F : blocks - 1) | (blocks == 0 || !hblank && blockBytes == 0 ? 0x80 : 0));

        public void HBlank()
        {
            if (hblank && blocks > 0 && blockBytes == 0)
                blockBytes = 16;
        }

        public void LCDDisabled()
        {
            if (!hblank || blocks == 0) return;
            hblank = false;
            blockBytes = 16;
        }

        public void TickVideo()
        {
            if (blockBytes == 0 || ++videoClock < 2)
                return;
            videoClock = 0;
            byte value = source is >= 0x8000 and < 0xA000 or >= 0xE000 ? (byte)0xFF : bus.Read((ushort)source, true);
            int physical = destination | ((bus.Registers[0x4F] & 1) << 13);
            if (Debugger.MemoryWatches.Active)
                Debugger.MemoryWatches.Device(bus, source is >= 0x8000 and < 0xA000 or >= 0xE000 ? -1 : source, Debugger.MemoryWatches.Vram, physical, value);
            bus.ram.VRAM[physical] = value;
            bus.ppu.RecordWrite(physical, value);
            source = (source + 1) & 0xFFFF;
            destination = (destination + 1) & 0x1FFF;
            if (--blockBytes != 0)
                return;
            blocks--;
            bus.Registers[0x51] = (byte)(source >> 8);
            bus.Registers[0x52] = (byte)source;
            bus.Registers[0x53] = (byte)(destination >> 8);
            bus.Registers[0x54] = (byte)destination;
            if (blocks > 0 && !hblank)
                blockBytes = 16;
        }
    }
}
