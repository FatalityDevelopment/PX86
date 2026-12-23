using PX86.NESEmulator.HWController;

namespace PX86.NESEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        public readonly RAM ram = new();
        public readonly Cartridge cartridge;
        public readonly PPU ppu;
        public readonly APU apu;
        public readonly Controller controllers;
        public long Cycles;
        public long DMAStallCycles;
        private int oamDMAPage = -1;
        internal byte openBus;

        public Bus()
        {
            cartridge = new Cartridge(this);
            ppu = new PPU(this);
            apu = new APU(this);
            controllers = new Controller();
        }

        public void Reset()
        {
            new Span<byte>(ram.WRAM, RAM.SIZE_WRAM).Clear();
            new Span<byte>(ram.VRAM, RAM.SIZE_VRAM).Clear();
            new Span<byte>(ram.OAM, RAM.SIZE_OAM).Fill(0xFF);
            new Span<byte>(ram.Palette, RAM.SIZE_Palette).Clear();
            Cycles = 0;
            DMAStallCycles = 0;
            oamDMAPage = -1;
            openBus = 0;
            cartridge.Reset();
            controllers.Reset();
            apu.Reset();
            ppu.Reset();
        }

        // CPU accesses consume a cycle; unclocked bus accesses are used by DMA and hardware.
        public byte Read_CPU(int address)
        {
            // Both DMA units halt only a CPU read. Consecutive writes (including
            // an RMW of $4014) finish before the final page value is transferred.
            if (oamDMAPage >= 0 || apu.DMARequestCycle >= 0 && Cycles + 1 >= apu.DMARequestCycle)
                RunDMA(address);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Cpu(this, address, false, 0);
            Advance(1);
            return Read(address);
        }

        // An opcode or operand fetch: a CPU read the DMA units halt, but not a data access, so
        // no memory watch.
        public byte Fetch_CPU(int address)
        {
            if (oamDMAPage >= 0 || apu.DMARequestCycle >= 0 && Cycles + 1 >= apu.DMARequestCycle)
                RunDMA(address);
            Advance(1);
            return Read(address);
        }

        // The pending OAM DMA and DMC sample fetches, run while the CPU's read at address halts.
        private void RunDMA(int address)
        {
            int oamIndex = 0;
            int page = oamDMAPage;
            oamDMAPage = -1;
            byte oamData = 0;
            bool oamHasData = false;
            int dmcPhase = 0;
            bool halt = true;
            while (halt || page >= 0 || dmcPhase != 0 ||
                apu.DMARequestCycle >= 0 && Cycles + 1 >= apu.DMARequestCycle)
            {
                bool get = ((Cycles + 1) & 1) == 0;
                bool dmcStarting = dmcPhase == 0 && apu.DMARequestCycle >= 0 &&
                    Cycles + 1 >= apu.DMARequestCycle;
                bool dmcGet = dmcPhase == 2 && get;
                Advance(1);
                DMAStallCycles++;

                if (halt)
                    Read(address);
                else if (dmcGet)
                {
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(this, apu.DMAAddress);
                    apu.CompleteDMA(Read(apu.DMAAddress));
                }
                else if (page >= 0 && get && !oamHasData)
                {
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(this, (page << 8) | oamIndex);
                    oamData = Read((page << 8) | oamIndex);
                    oamHasData = true;
                }
                else if (page >= 0 && !get && oamHasData)
                {
                    ppu.OAMDMA(oamData);
                    oamHasData = false;
                    if (++oamIndex == 256) page = -1;
                }
                else if (address is < 0x4000 or > 0x401F)
                    Read(address);

                if (dmcGet) dmcPhase = 0;
                else if (dmcStarting) dmcPhase = 1;
                else if (dmcPhase == 1) dmcPhase = 2;
                halt = false;
            }
        }

        public void Write_CPU(int address, byte value)
        {
            Advance(1);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Cpu(this, address, true, value);
            Write(address, value);
        }

        public byte Read(int address)
        {
            address &= 0xFFFF;
            if (address < 0x2000) return openBus = ram.WRAM[address & 0x7FF];
            if (address < 0x4000) return openBus = ppu.ReadRegister(address);
            if (address == 0x4015) return openBus = apu.ReadStatus();
            if (address == 0x4016 || address == 0x4017) return openBus = controllers.Read(address & 1);
            if (address >= 0x4020) return openBus = cartridge.ReadCPU(address);
            return openBus;
        }

        public void Write(int address, byte value)
        {
            address &= 0xFFFF;
            openBus = value;
            if (address < 0x2000) ram.WRAM[address & 0x7FF] = value;
            else if (address < 0x4000) ppu.WriteRegister(address, value);
            else if (address == 0x4014)
            {
                oamDMAPage = value;
            }
            else if (address == 0x4016) controllers.Write(value);
            else if (address is >= 0x4000 and <= 0x4017) apu.Write(address, value);
            else if (address >= 0x4020) cartridge.WriteCPU(address, value);
        }

        public void Advance(int cycles)
        {
            for (int i = 0; i < cycles; i++)
            {
                Cycles++;
                apu.Tick();
                ppu.Tick();
                ppu.Tick();
                ppu.Tick();
            }
        }
    }
}
