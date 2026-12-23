using System;
using System.Runtime.InteropServices;
using PX86.SNESEmulator.HWController;
using PX86.SNESEmulator.GSU;
using MainCPU = PX86.SNESEmulator.SCPU.SCPU;
using AudioCPU = PX86.SNESEmulator.SMP.SMP;

namespace PX86.SNESEmulator.Memory
{
    public unsafe struct MapEntry
    {
        public byte* mem8;
        public int pBase;
        public int size;
        public byte ramType;
        public byte cycles;
        // Bit 0 read / bit 1 write: the page holds bytes a memory watch covers (Debugger.MemoryWatches).
        public byte watch;
    }

    public sealed unsafe partial class Bus : IDisposable
    {
        public const int RAM_TYPE_UNMAPPED = 0;
        public const int RAM_TYPE_WRAM = 1;
        public const int RAM_TYPE_ROM = 2;
        public const int RAM_TYPE_SRAM = 3;
        public const int RAM_TYPE_HARDWARE = 4;

        private static readonly byte[] gsuROMConflictVector = { 0, 1, 0, 1, 4, 1, 0, 1, 0, 1, 8, 1, 0, 1, 12, 1 };

        public readonly MapEntry[] table = new MapEntry[0x1000];
        public readonly Cartridge cartridge;
        public readonly Controller controllers = new Controller();
        public readonly PPU ppu = new PPU();
        public readonly DMAC dmac;
        public readonly CPUIO cpuio = new CPUIO();
        private int wramPortAddress;
        public readonly APUPorts ports = new APUPorts();
        public readonly DSP dsp;
        public readonly GSUProcessor gsu;
        public byte AudioControl;
        public readonly byte[] AudioTimerTargets = new byte[3];
        public readonly byte[] AudioTimerOutputs = new byte[3];
        private readonly ushort[] audioTimerStages = new ushort[3];
        private long audioTimerClock;
        public bool AutoJoypadEnabled;
        public bool AudioIPL = true;
        public byte OpenBus;
        internal Func<int>? SynchronizeVideo;
        internal int DMAAccessDepth;

        internal int SynchronizeDevices(MainCPU cpu)
        {
            if (DMAAccessDepth != 0 || SynchronizeVideo == null)
                return 0;
            // HDMA uses the DMA scratch register even when it interrupts a
            // normal CPU access. Preserve the caller's in-flight bus value.
            uint scratch = cpu.GPr[MainCPU.DMA].u32;
            int result = SynchronizeVideo();
            cpu.GPr[MainCPU.DMA].u32 = scratch;
            return result;
        }

        private GCHandle romPin;
        private GCHandle sramPin;

        public Bus()
        {
            cartridge = new Cartridge(this);
            dsp = new DSP(ports);
            gsu = new GSUProcessor(this);
            dmac = new DMAC(this);
            InitializeMap();
        }

        //---------------------------------------------------------------------------------------------------------- Memory Map
        // Unpopulated ROM address lines mirror the final populated power-of-two
        // region. Modulo incorrectly maps the upper mirror of a 1.5 MiB ROM
        // back to its first 512 KiB instead of its last 512 KiB.
        internal static int MirrorROM(int address, int size)
        {
            int origin = 0;
            int bit = 1 << 23;
            while (address >= size)
            {
                while ((address & bit) == 0)
                    bit >>= 1;
                address -= bit;
                if (size > bit)
                {
                    size -= bit;
                    origin += bit;
                }
            }
            return origin + address;
        }

        // Resolve bank/mirror and cartridge mapping when the map is built, never in the CPU access path.
        private void MapRegion(uint address, int size, byte* memory, int memorySize, int physicalBase, byte ramType)
        {
            for (int offset = 0; offset < size; offset += 0x1000)
            {
                ref MapEntry entry = ref table[(address + (uint)offset) >> 12];

                entry.mem8 = memory;
                entry.size = memorySize;
                entry.pBase = memorySize == 0 ? 0 : ramType == RAM_TYPE_ROM
                    ? MirrorROM(physicalBase + offset, memorySize)
                    : (physicalBase + offset) % memorySize;
                entry.ramType = ramType;
                entry.cycles = (byte)(ramType == RAM_TYPE_ROM && cartridge.FastROM && (cpuio.MEMSEL & 1) != 0 && address + (uint)offset >= 0x800000 ? 6 : 8);
            }
        }

        public void InitializeMap()
        {
            Array.Clear(table);

            if (romPin.IsAllocated)
                romPin.Free();

            if (sramPin.IsAllocated)
                sramPin.Free();

            byte* wram = RAM.WRAM;
            MapRegion(0x7E0000, RAM.SIZE_WRAM, wram, RAM.SIZE_WRAM, 0, RAM_TYPE_WRAM);

            for (int bank = 0; bank < 0x40; bank++)
            {
                uint first = (uint)bank << 16;
                uint mirror = (uint)(bank + 0x80) << 16;

                MapRegion(first, 0x2000, wram, RAM.SIZE_WRAM, 0, RAM_TYPE_WRAM);
                MapRegion(mirror, 0x2000, wram, RAM.SIZE_WRAM, 0, RAM_TYPE_WRAM);
                MapRegion(first + 0x2000, 0x4000, null, 0, 0, RAM_TYPE_HARDWARE);
                MapRegion(mirror + 0x2000, 0x4000, null, 0, 0, RAM_TYPE_HARDWARE);
            }

            if (cartridge.ROMSize != 0)
            {
                romPin = GCHandle.Alloc(cartridge.ROM, GCHandleType.Pinned);
                byte* rom = (byte*)romPin.AddrOfPinnedObject();

                for (int bank = 0; bank < 0x100; bank++)
                {
                    if (bank == 0x7E || bank == 0x7F)
                        continue;

                    int start = (bank & 0x40) == 0 ? 0x8000 : 0;
                    uint bankAddress = (uint)bank << 16;

                    for (int offset = start; offset < 0x10000; offset += 0x1000)
                    {
                        int physical = cartridge.HiROM
                            ? ((bank & 0x3F) << 16) | offset
                            : ((bank & 0x7F) << 15) | (offset & 0x7FFF);
                        if (cartridge.ExtendedROM && (bank & 0x80) == 0) physical += 0x400000;

                        MapRegion(bankAddress + (uint)offset, 0x1000, rom, cartridge.ROMSize, physical, RAM_TYPE_ROM);
                    }
                }
            }

            // Super FX cartridges expose a linear ROM mirror in banks $40-$5F/$C0-$DF.
            if (cartridge.SuperFX && cartridge.ROMSize != 0)
            {
                byte* rom = (byte*)romPin.AddrOfPinnedObject();
                for (int bank = 0x40; bank <= 0x5F; bank++)
                {
                    int physical = (bank - 0x40) << 16;
                    MapRegion((uint)bank << 16, 0x10000, rom, cartridge.ROMSize, physical, RAM_TYPE_ROM);
                    MapRegion((uint)(bank + 0x80) << 16, 0x10000, rom, cartridge.ROMSize, physical, RAM_TYPE_ROM);
                }
            }

            if (cartridge.SRAMSize != 0)
            {
                sramPin = GCHandle.Alloc(cartridge.SRAM, GCHandleType.Pinned);
                byte* sram = (byte*)sramPin.AddrOfPinnedObject();

                if (cartridge.HiROM)
                {
                    for (int bank = 0x20; bank <= 0x3F; bank++)
                    {
                        int physical = (bank & 0x1F) << 13;
                        MapRegion(((uint)bank << 16) + 0x6000, 0x2000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                        MapRegion(((uint)(bank + 0x80) << 16) + 0x6000, 0x2000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                    }
                }
                else
                {
                    for (int bank = 0x70; bank <= 0x7D; bank++)
                    {
                        int physical = (bank - 0x70) << 15;
                        MapRegion((uint)bank << 16, 0x8000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                    }

                    for (int bank = 0xF0; bank <= 0xFF; bank++)
                    {
                        int physical = (bank - 0xF0) << 15;
                        MapRegion((uint)bank << 16, 0x8000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                    }
                }

                if (cartridge.SuperFX)
                {
                    // The GSU framebuffer is shared Game Pak RAM, not PPU VRAM.
                    for (int bank = 0x70; bank <= 0x71; bank++)
                    {
                        int physical = (bank - 0x70) << 16;
                        MapRegion((uint)bank << 16, 0x10000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                        MapRegion((uint)(bank + 0x80) << 16, 0x10000, sram, cartridge.SRAMSize, physical, RAM_TYPE_SRAM);
                    }
                    for (int bank = 0; bank < 0x40; bank++)
                    {
                        MapRegion(((uint)bank << 16) + 0x6000, 0x2000, sram, cartridge.SRAMSize, 0, RAM_TYPE_SRAM);
                        MapRegion(((uint)(bank + 0x80) << 16) + 0x6000, 0x2000, sram, cartridge.SRAMSize, 0, RAM_TYPE_SRAM);
                    }
                }
            }
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.MarkMap(this);
        }

        public bool IsABusIO(uint address)
        {
            return (address & 0x40FF00) == 0x2100 || (address & 0x40FE00) == 0x4000
                || (address & 0x40FFE0) == 0x4200 || (address & 0x40FF80) == 0x4300;
        }


        //---------------------------------------------------------------------------------------------------------- GSU Read
        // GSU ROM occupies banks $00-$5F. Cartridge RAM is mirrored over $60-$7F.
        // All physical GSU reads, including the 512-byte hardware instruction cache, occur here.
        public int Read_GSU(GSUProcessor cpu, uint memAddr, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                case 16:
                    break;
                default:
                    return GSUProcessor.HardwareUnavailable;
            }

            memAddr &= 0xFFFFFF;
            int bank = (int)((memAddr >> 16) & 0x7F);
            int position = (int)(memAddr & 0xFFFF);
            int value = 0;

            if (regIndex == GSUProcessor.OPCODE)
            {
                int offset = (ushort)(position - cpu.cacheBase);
                if (offset < 512)
                {
                    int line = offset >> 4;
                    if (!cpu.cacheValid[line])
                    {
                        int start = offset & ~15;
                        for (int i = 0; i < 16; i++)
                        {
                            cpu.Step(cpu.clockSelect != 0 ? 5 : 6);
                            int addr = (ushort)(cpu.cacheBase + start + i);
                            int physical = bank < 0x40 ? ((bank << 15) | (addr & 0x7FFF)) : ((bank & 0x1F) << 16) | addr;
                            if (bank >= 0x60 && cartridge.SRAMSize != 0)
                                cpu.cache[start + i] = cartridge.SRAM[(((bank & 0x1F) << 16) | addr) % cartridge.SRAMSize];
                            else if (cartridge.ROMSize != 0)
                                cpu.cache[start + i] = cartridge.ROM[MirrorROM(physical, cartridge.ROMSize)];
                        }
                        cpu.cacheValid[line] = true;
                    }
                    else
                        cpu.Step(cpu.clockSelect != 0 ? 1 : 2);
                    cpu.GPr[regIndex].u16 = cpu.cache[offset];
                    return 0;
                }
                if (bank <= 0x5F) cpu.SyncROM();
                else cpu.SyncRAM();
                cpu.Step(cpu.clockSelect != 0 ? 5 : 6);
            }

            if (bank < 0x40 && cartridge.ROMSize != 0)
            {
                int index = MirrorROM((bank << 15) | (position & 0x7FFF), cartridge.ROMSize);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Gsu(regIndex, true, index, bits, false, 0);
                value = cartridge.ROM[index];
                if (bits == 16)
                    value |= cartridge.ROM[(index ^ 1) % cartridge.ROMSize] << 8;
            }
            else if (bank >= 0x40 && bank <= 0x5F && cartridge.ROMSize != 0)
            {
                int index = MirrorROM((int)(memAddr & 0x1FFFFF), cartridge.ROMSize);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Gsu(regIndex, true, index, bits, false, 0);
                value = cartridge.ROM[index];
                if (bits == 16)
                    value |= cartridge.ROM[(index ^ 1) % cartridge.ROMSize] << 8;
            }
            else if (bank >= 0x60 && cartridge.SRAMSize != 0)
            {
                int index = (int)(memAddr & 0x1FFFFF) % cartridge.SRAMSize;
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Gsu(regIndex, false, index, bits, false, 0);
                value = cartridge.SRAM[index];
                if (bits == 16)
                    value |= cartridge.SRAM[(index ^ 1) % cartridge.SRAMSize] << 8;
            }

            cpu.GPr[regIndex].u16 = (ushort)value;
            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- GSU Write
        public int Write_GSU(GSUProcessor cpu, uint memAddr, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                case 16:
                    break;
                default:
                    return GSUProcessor.HardwareUnavailable;
            }

            memAddr &= 0xFFFFFF;
            int bank = (int)((memAddr >> 16) & 0x7F);
            if (bank < 0x60 || cartridge.SRAMSize == 0)
                return 0;

            int index = (int)(memAddr & 0x1FFFFF) % cartridge.SRAMSize;
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Gsu(regIndex, false, index, bits, true, cpu.GPr[regIndex].u16);
            cartridge.SRAM[index] = (byte)cpu.GPr[regIndex].u16;
            if (bits == 16)
                cartridge.SRAM[(index ^ 1) % cartridge.SRAMSize] = (byte)(cpu.GPr[regIndex].u16 >> 8);
            cartridge.Dirty = true;

            return 0;
        }

        //---------------------------------------------------------------------------------------------------------- S-CPU Read
        public int Read_SCPU(MainCPU cpu, uint memAddr, int regIndex, int bits)
        {
            int synchronization = SynchronizeDevices(cpu);
            if (synchronization < 0) return synchronization;
            memAddr &= 0xFFFFFF;
            MapEntry first = table[memAddr >> 12];
            if (first.watch != 0) Debugger.MemoryWatches.CpuByte(cpu, first, memAddr, false, regIndex, 0);

            if (cartridge.SuperFX && first.ramType is RAM_TYPE_ROM or RAM_TYPE_SRAM)
            {
                long result = gsu.Synchronize(cpu.runState->Count);
                if (result < 0) return (int)result;
                if (gsu.IRQ) cpu.runState->IRQ = true;
            }

            int offset = first.pBase + (int)(memAddr & 0xFFF);
            byte low = OpenBus;

            if (first.mem8 != null)
            {
                if (offset >= first.size)
                    offset %= first.size;

                low = first.mem8[offset];
            }

            if (cartridge.SuperFX && gsu.Running)
            {
                if (first.ramType == RAM_TYPE_ROM && gsu.OwnsROM)
                {
                    // The GSU owns the ROM bus while RON is asserted.
                    // These are the hardware's fixed instruction-vector bytes.
                    low = gsuROMConflictVector[(int)(memAddr & 15)];
                }
                else if (first.ramType == RAM_TYPE_SRAM && gsu.OwnsRAM)
                {
                    low = OpenBus;
                }
            }

            int cycles = CPUAccessClocks(memAddr);

            switch (bits)
            {
                case 8:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE)
                    {
                        ushort io = (ushort)memAddr;
                        switch (io)
                        {
                            case >= 0x3000 and <= 0x34FF when cartridge.SuperFX:
                                long gsuResult = gsu.Synchronize(cpu.runState->Count);
                                if (gsuResult < 0)
                                    return (int)gsuResult;
                                if (gsu.IRQ)
                                    cpu.runState->IRQ = true;

                                if (io <= 0x301F)
                                {
                                    ushort value = gsu.GPr[(io >> 1) & 15].u16;
                                    low = (byte)((io & 1) != 0 ? value >> 8 : value);
                                }
                                else if (io >= 0x3100 && io <= 0x32FF)
                                {
                                    low = gsu.cache[(io - 0x3100 + gsu.cacheBase) & 511];
                                }
                                else
                                {
                                    switch (io)
                                    {
                                        case 0x3030: low = (byte)(gsu.status & 0x7E); break;
                                        case 0x3031:
                                            low = (byte)((gsu.status >> 8) & 0x9F);
                                            gsu.status &= unchecked((ushort)~GSUProcessor.FlagIRQ);
                                            break;
                                        case 0x3034: low = gsu.programBank; break;
                                        case 0x3036: low = gsu.romBank; break;
                                        case 0x303B: low = 4; break;
                                        case 0x303C: low = gsu.ramBank; break;
                                        case 0x303E: low = (byte)gsu.cacheBase; break;
                                        case 0x303F: low = (byte)(gsu.cacheBase >> 8); break;
                                        default: low = OpenBus; break;
                                    }
                                }
                                if (io == 0x3031 && !gsu.IRQ)
                                    cpu.runState->IRQ = (cpuio.TIMEUP & 0x80) != 0;
                                break;

                            case 0x4016:
                                low = (byte)((OpenBus & 0xFC) | controllers.Read4016());
                                break;

                            case 0x4017:
                                low = (byte)((OpenBus & 0xE0) | controllers.Read4017());
                                break;

                            case >= 0x2100 and <= 0x213F:
                                ppu.CounterLatchEnabled = (cpuio.WRIO & 0x80) != 0;
                                if (io == 0x2137 && ppu.CounterLatchEnabled)
                                {
                                    long beam = cpu.runState->Count;
                                    ppu.LatchCounters(SynchronizeVideo != null ? ppu.BeamHorizontal : (int)((beam % PPUVulkan.ScanlineCyclesTotal) / 4),
                                        SynchronizeVideo != null ? ppu.BeamVertical : (int)((beam / PPUVulkan.ScanlineCyclesTotal) % cartridge.Scanlines));
                                }
                                if (!ppu.ReadRegister(io, out low)) low = OpenBus;
                                if (io == 0x2137)
                                    low = OpenBus;
                                break;

                            case >= 0x2140 and <= 0x2143:
                                low = ports.APUToCPU[io & 3];
                                break;

                            case 0x2180:
                                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.WRAM + wramPortAddress, 1, false, 0);
                                low = RAM.WRAM[wramPortAddress];
                                wramPortAddress = (wramPortAddress + 1) & 0x1FFFF;
                                break;

                            case >= 0x4300 and <= 0x437F:
                                low = dmac.ReadRegister(io);
                                break;

                            case >= 0x4210 and <= 0x4217:
                                low = cpuio.Read(io, OpenBus, cpu.runState->Count);
                                if (io == 0x4211)
                                    cpu.runState->IRQ = cartridge.SuperFX && gsu.IRQ;
                                break;

                            case >= 0x4218 and <= 0x421F:
                                low = (byte)(controllers.AutoResult[(io - 0x4218) >> 1] >> (((io - 0x4218) & 1) * 8));
                                break;

                            default:
                                // Unused or write-only CPU/PPU registers return the bus value.
                                // They are not missing hardware failures.
                                break;
                        }
                    }

                    cpu.GPr[regIndex].u8 = low;
                    OpenBus = low;
                    break;
                }

                case 16:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE || table[((memAddr + 1) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE)
                    {
                        int result = Read_SCPU(cpu, memAddr, MainCPU.DMA, 8);
                        if (result < 0)
                            return result;

                        byte portLow = cpu.GPr[MainCPU.DMA].u8;
                        result = Read_SCPU(cpu, (memAddr + 1) & 0xFFFFFF, MainCPU.DMA, 8);
                        if (result < 0)
                            return result;

                        cpu.GPr[regIndex].u16 = (ushort)(portLow | (cpu.GPr[MainCPU.DMA].u8 << 8));
                        return 0;
                    }

                    uint address = (memAddr + 1) & 0xFFFFFF;
                    MapEntry second = table[address >> 12];
                    if (second.watch != 0) Debugger.MemoryWatches.CpuByte(cpu, second, address, false, regIndex, 0);

                    byte high = low;

                    if (second.mem8 != null)
                    {
                        offset = second.pBase + (int)(address & 0xFFF);

                        if (offset >= second.size)
                            offset %= second.size;

                        high = second.mem8[offset];
                    }

                    if (cartridge.SuperFX && gsu.Running)
                    {
                        if (second.ramType == RAM_TYPE_ROM && gsu.OwnsROM)
                            high = gsuROMConflictVector[(int)(address & 15)];
                        else if (second.ramType == RAM_TYPE_SRAM && gsu.OwnsRAM)
                            high = low;
                    }

                    cpu.GPr[regIndex].u16 = (ushort)(low | (high << 8));
                    OpenBus = high;
                    cycles += CPUAccessClocks(memAddr + 1);
                    break;
                }

                case 24:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE ||
                        table[((memAddr + 1) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE ||
                        table[((memAddr + 2) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE)
                    {
                        uint total = 0;
                        for (int part = 0; part < 3; part++)
                        {
                            int result = Read_SCPU(cpu, (memAddr + (uint)part) & 0xFFFFFF, MainCPU.DMA, 8);
                            if (result < 0)
                                return result;
                            total |= (uint)cpu.GPr[MainCPU.DMA].u8 << (part * 8);
                        }
                        cpu.GPr[regIndex].u32 = total;
                        return 0;
                    }

                    uint secondAddress = (memAddr + 1) & 0xFFFFFF;
                    uint thirdAddress = (memAddr + 2) & 0xFFFFFF;
                    MapEntry second = table[secondAddress >> 12];
                    MapEntry third = table[thirdAddress >> 12];
                    if ((second.watch | third.watch) != 0)
                    {
                        Debugger.MemoryWatches.CpuByte(cpu, second, secondAddress, false, regIndex, 0);
                        Debugger.MemoryWatches.CpuByte(cpu, third, thirdAddress, false, regIndex, 0);
                    }

                    byte high = low;

                    if (second.mem8 != null)
                    {
                        offset = second.pBase + (int)(secondAddress & 0xFFF);

                        if (offset >= second.size)
                            offset %= second.size;

                        high = second.mem8[offset];
                    }

                    if (cartridge.SuperFX && gsu.Running)
                    {
                        if (second.ramType == RAM_TYPE_ROM && gsu.OwnsROM)
                            high = gsuROMConflictVector[(int)(secondAddress & 15)];
                        else if (second.ramType == RAM_TYPE_SRAM && gsu.OwnsRAM)
                            high = low;
                    }

                    byte upper = high;

                    if (third.mem8 != null)
                    {
                        offset = third.pBase + (int)(thirdAddress & 0xFFF);

                        if (offset >= third.size)
                            offset %= third.size;

                        upper = third.mem8[offset];
                    }

                    if (cartridge.SuperFX && gsu.Running)
                    {
                        if (third.ramType == RAM_TYPE_ROM && gsu.OwnsROM)
                            upper = gsuROMConflictVector[(int)(thirdAddress & 15)];
                        else if (third.ramType == RAM_TYPE_SRAM && gsu.OwnsRAM)
                            upper = high;
                    }

                    cpu.GPr[regIndex].u32 = (uint)(low | (high << 8) | (upper << 16));
                    OpenBus = upper;
                    cycles += CPUAccessClocks(memAddr + 1) + CPUAccessClocks(memAddr + 2);
                    break;
                }

                default:
                    return MainCPU.HardwareUnavailable;
            }

            cpu.runState->Count += cycles;
            return SynchronizeDevices(cpu);
        }

        //---------------------------------------------------------------------------------------------------------- S-CPU Write
        private int CPUAccessClocks(uint address)
        {
            address &= 0xFFFFFF;
            if ((address & 0x408000) != 0)
                return (address & 0x800000) != 0 && (cpuio.MEMSEL & 1) != 0 ? 6 : 8;
            if (((address + 0x6000) & 0x4000) != 0)
                return 8;
            return ((address - 0x4000) & 0x7E00) != 0 ? 6 : 12;
        }

        public int Write_SCPU(MainCPU cpu, uint memAddr, int regIndex, int bits)
        {
            int synchronization = SynchronizeDevices(cpu);
            if (synchronization < 0) return synchronization;
            memAddr &= 0xFFFFFF;
            MapEntry first = table[memAddr >> 12];
            if (first.watch != 0) Debugger.MemoryWatches.CpuByte(cpu, first, memAddr, true, regIndex, cpu.GPr[regIndex].u8);
            if (cartridge.SuperFX && first.ramType is RAM_TYPE_ROM or RAM_TYPE_SRAM)
            {
                long result = gsu.Synchronize(cpu.runState->Count);
                if (result < 0) return (int)result;
                if (gsu.IRQ) cpu.runState->IRQ = true;
            }

            uint value = cpu.GPr[regIndex].u32;
            int cycles = CPUAccessClocks(memAddr);

            switch (bits)
            {
                case 8:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE)
                    {
                        ushort io = (ushort)memAddr;
                        byte output = (byte)value;

                        switch (io)
                        {
                            case >= 0x2100 and <= 0x2133:
                                ppu.WriteRegister(io, output);
                                break;

                            case >= 0x3000 and <= 0x34FF when cartridge.SuperFX:
                                long gsuResult = gsu.Synchronize(cpu.runState->Count);
                                if (gsuResult < 0)
                                    return (int)gsuResult;

                                if (io <= 0x301F)
                                {
                                    int index = (io >> 1) & 15;
                                    if ((io & 1) == 0)
                                        gsu.WriteR(index, (gsu.GPr[index].u16 & 0xFF00) | output);
                                    else
                                        gsu.WriteR(index, (gsu.GPr[index].u16 & 0x00FF) | (output << 8));

                                    if (io == 0x301F)
                                    {
                                        gsu.status |= GSUProcessor.FlagG;
                                        gsu.credit = 0;
                                        gsu.pipeline = 1;
                                        gsu.PipelineAddress = GSUProcessor.Started;
                                        gsu.pcWritten = false;
                                    }
                                }
                                else if (io >= 0x3100 && io <= 0x32FF)
                                {
                                    int index = (io - 0x3100 + gsu.cacheBase) & 511;
                                    gsu.cache[index] = output;
                                    if ((index & 15) == 15)
                                        gsu.cacheValid[index >> 4] = true;
                                }
                                else
                                {
                                    switch (io)
                                    {
                                        case 0x3030:
                                        {
                                            bool running = gsu.Running;
                                            gsu.status = (ushort)((gsu.status & 0xFF00) | (output & 0x7E));
                                            if (running && !gsu.Running)
                                            {
                                                gsu.cacheBase = 0;
                                                Array.Clear(gsu.cacheValid);
                                            }
                                            break;
                                        }
                                        case 0x3031: gsu.status = (ushort)((gsu.status & 0x00FF) | ((output & 0x1F) << 8)); break;
                                        case 0x3033: gsu.backupRAM = (byte)(output & 1); break;
                                        case 0x3034:
                                            gsu.programBank = (byte)(output & 0x7F);
                                            Array.Clear(gsu.cacheValid);
                                            break;
                                        case 0x3037: gsu.config = output; break;
                                        case 0x3038:
                                            gsu.FlushPixelCache();
                                            gsu.screenBase = output;
                                            break;
                                        case 0x3039: gsu.clockSelect = (byte)(output & 1); break;
                                        case 0x303A:
                                            gsu.FlushPixelCache();
                                            gsu.screenMode = output;
                                            break;
                                    }
                                }
                                break;

                            case 0x2180:
                                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.WRAM + wramPortAddress, 1, true, output);
                                RAM.WRAM[wramPortAddress] = output;
                                wramPortAddress = (wramPortAddress + 1) & 0x1FFFF;
                                break;

                            case 0x2181:
                                wramPortAddress = (wramPortAddress & 0x1FF00) | output;
                                break;

                            case 0x2182:
                                wramPortAddress = (wramPortAddress & 0x100FF) | (output << 8);
                                break;

                            case 0x2183:
                                wramPortAddress = (wramPortAddress & 0x0FFFF) | ((output & 1) << 16);
                                break;

                            case >= 0x4300 and <= 0x437F:
                                dmac.WriteRegister(io, output);
                                break;

                            case 0x4016:
                                controllers.Write4016(output);
                                break;

                            case >= 0x2140 and <= 0x2143:
                                ports.CPUToAPU[io & 3] = output;
                                break;

                            case >= 0x4200 and <= 0x420A:
                            {
                                byte previous = cpuio.NMITIMEN;
                                if (io == 0x4201 && (cpuio.WRIO & 0x80) != 0 && (output & 0x80) == 0)
                                {
                                    long beam = cpu.runState->Count;
                                    ppu.LatchCounters(SynchronizeVideo != null ? ppu.BeamHorizontal : (int)((beam % PPUVulkan.ScanlineCyclesTotal) / 4),
                                        SynchronizeVideo != null ? ppu.BeamVertical : (int)((beam / PPUVulkan.ScanlineCyclesTotal) % cartridge.Scanlines));
                                }
                                cpuio.Write(io, output, cpu.runState->Count);
                                AutoJoypadEnabled = (cpuio.NMITIMEN & 1) != 0;

                                if (io == 0x4200 && cpuio.VBlank && (previous & 0x80) == 0 && (output & 0x80) != 0)
                                    cpu.runState->NMI = true;
                                if (io == 0x4200 && (output & 0x30) == 0)
                                    cpu.runState->IRQ = cartridge.SuperFX && gsu.IRQ;
                                break;
                            }

                            case 0x420D:
                                cpuio.Write(io, output, cpu.runState->Count);
                                InitializeMap();
                                break;

                            case 0x420B:
                            {
                                int result = dmac.StartDMA(cpu, output);
                                if (result < 0)
                                    return result;
                                break;
                            }

                            case 0x420C:
                                dmac.HDMAChannels = output;
                                dmac.HDMAActive = (byte)(output & ~dmac.HDMACompleted);
                                break;

                            default:
                                // Unconnected / read-only I/O ignores writes.
                                break;
                        }
                    }

                    if (first.mem8 != null && first.ramType != RAM_TYPE_ROM)
                    {
                        int offset = first.pBase + (int)(memAddr & 0xFFF);

                        if (offset >= first.size)
                            offset %= first.size;

                        first.mem8[offset] = (byte)value;
                        if (first.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    OpenBus = (byte)value;
                    break;
                }

                case 16:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE || table[((memAddr + 1) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE)
                    {
                        cpu.GPr[MainCPU.DMA].u8 = (byte)value;
                        int result = Write_SCPU(cpu, memAddr, MainCPU.DMA, 8);
                        if (result < 0)
                            return result;

                        cpu.GPr[MainCPU.DMA].u8 = (byte)(value >> 8);
                        return Write_SCPU(cpu, (memAddr + 1) & 0xFFFFFF, MainCPU.DMA, 8);
                    }

                    uint secondAddress = (memAddr + 1) & 0xFFFFFF;
                    MapEntry second = table[secondAddress >> 12];
                    if (second.watch != 0) Debugger.MemoryWatches.CpuByte(cpu, second, secondAddress, true, regIndex, (byte)(value >> 8));

                    if (first.mem8 != null && first.ramType != RAM_TYPE_ROM)
                    {
                        int offset = first.pBase + (int)(memAddr & 0xFFF);

                        if (offset >= first.size)
                            offset %= first.size;

                        first.mem8[offset] = (byte)value;
                        if (first.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    if (second.mem8 != null && second.ramType != RAM_TYPE_ROM)
                    {
                        int offset = second.pBase + (int)(secondAddress & 0xFFF);

                        if (offset >= second.size)
                            offset %= second.size;

                        second.mem8[offset] = (byte)(value >> 8);
                        if (second.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    OpenBus = (byte)(value >> 8);
                    cycles += CPUAccessClocks(memAddr + 1);
                    break;
                }

                case 24:
                {
                    if (first.ramType == RAM_TYPE_HARDWARE ||
                        table[((memAddr + 1) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE ||
                        table[((memAddr + 2) & 0xFFFFFF) >> 12].ramType == RAM_TYPE_HARDWARE)
                    {
                        for (int part = 0; part < 3; part++)
                        {
                            cpu.GPr[MainCPU.DMA].u8 = (byte)(value >> (part * 8));
                            int result = Write_SCPU(cpu, (memAddr + (uint)part) & 0xFFFFFF, MainCPU.DMA, 8);
                            if (result < 0)
                                return result;
                        }
                        return 0;
                    }

                    uint secondAddress = (memAddr + 1) & 0xFFFFFF;
                    uint thirdAddress = (memAddr + 2) & 0xFFFFFF;
                    MapEntry second = table[secondAddress >> 12];
                    MapEntry third = table[thirdAddress >> 12];
                    if ((second.watch | third.watch) != 0)
                    {
                        Debugger.MemoryWatches.CpuByte(cpu, second, secondAddress, true, regIndex, (byte)(value >> 8));
                        Debugger.MemoryWatches.CpuByte(cpu, third, thirdAddress, true, regIndex, (byte)(value >> 16));
                    }

                    if (first.mem8 != null && first.ramType != RAM_TYPE_ROM)
                    {
                        int offset = first.pBase + (int)(memAddr & 0xFFF);

                        if (offset >= first.size)
                            offset %= first.size;

                        first.mem8[offset] = (byte)value;
                        if (first.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    if (second.mem8 != null && second.ramType != RAM_TYPE_ROM)
                    {
                        int offset = second.pBase + (int)(secondAddress & 0xFFF);

                        if (offset >= second.size)
                            offset %= second.size;

                        second.mem8[offset] = (byte)(value >> 8);
                        if (second.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    if (third.mem8 != null && third.ramType != RAM_TYPE_ROM)
                    {
                        int offset = third.pBase + (int)(thirdAddress & 0xFFF);

                        if (offset >= third.size)
                            offset %= third.size;

                        third.mem8[offset] = (byte)(value >> 16);
                        if (third.ramType == RAM_TYPE_SRAM) cartridge.Dirty = true;
                    }

                    OpenBus = (byte)(value >> 16);
                    cycles += CPUAccessClocks(memAddr + 1) + CPUAccessClocks(memAddr + 2);
                    break;
                }

                default:
                    return MainCPU.HardwareUnavailable;
            }

            cpu.runState->Count += cycles;
            return SynchronizeDevices(cpu);
        }

        //---------------------------------------------------------------------------------------------------------- S-SMP Read
        public int Read_SMP(AudioCPU cpu, ushort memAddr, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                {
                    byte value;

                    switch (memAddr)
                    {
                        case 0x00F2:
                            value = ports.DSPAddress;
                            break;

                        case 0x00F3:
                            value = ports.DSPRegisters[ports.DSPAddress & 0x7F];
                            break;

                        case >= 0x00F4 and <= 0x00F7:
                            value = ports.CPUToAPU[memAddr & 3];
                            break;

                        case >= 0x00FD and <= 0x00FF:
                        {
                            int timer = memAddr - 0x00FD;
                            value = AudioTimerOutputs[timer];
                            AudioTimerOutputs[timer] = 0;
                            break;
                        }

                        case 0x00F0 or 0x00F1 or 0x00FA or 0x00FB or 0x00FC:
                            value = 0;
                            break;

                        default:
                            value = AudioIPL && memAddr >= 0xFFC0
                                ? AudioCPU.IPLView[memAddr & 63] : RAM.ARAM[memAddr];
                            if (Debugger.MemoryWatches.AramActive && !(AudioIPL && memAddr >= 0xFFC0))
                                Debugger.MemoryWatches.SmpByte(cpu, memAddr, false, regIndex, value);
                            break;
                    }

                    cpu.GPr[regIndex].u8 = value;
                    cpu.runState->Count++;
                    return 0;
                }

                case 16:
                {
                    ushort secondAddress = (ushort)(memAddr + 1);
                    int result = Read_SMP(cpu, memAddr, AudioCPU.DATA, 8);
                    if (result < 0)
                        return result;
                    byte low = cpu.GPr[AudioCPU.DATA].u8;
                    result = Read_SMP(cpu, secondAddress, AudioCPU.DATA, 8);
                    if (result < 0)
                        return result;
                    cpu.GPr[regIndex].u16 = (ushort)(low | (cpu.GPr[AudioCPU.DATA].u8 << 8));
                    return 0;
                }

                default:
                    return AudioCPU.HardwareUnavailable;
            }
        }

        //---------------------------------------------------------------------------------------------------------- S-SMP Write
        public int Write_SMP(AudioCPU cpu, ushort memAddr, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                {
                    byte value = cpu.GPr[regIndex].u8;

                    switch (memAddr)
                    {
                        case 0x00F1:
                        {
                            byte enabled = (byte)(value & 7);
                            byte previouslyEnabled = (byte)(AudioControl & 7);
                            AudioControl = value;
                            AudioIPL = (value & 0x80) != 0;

                            if ((value & 0x10) != 0)
                            {
                                ports.CPUToAPU[0] = 0;
                                ports.CPUToAPU[1] = 0;
                            }

                            if ((value & 0x20) != 0)
                            {
                                ports.CPUToAPU[2] = 0;
                                ports.CPUToAPU[3] = 0;
                            }

                            for (int timer = 0; timer < 3; timer++)
                            {
                                if ((enabled & (1 << timer)) != 0 && (previouslyEnabled & (1 << timer)) == 0)
                                {
                                    audioTimerStages[timer] = 0;
                                    AudioTimerOutputs[timer] = 0;
                                }
                            }
                            break;
                        }

                        case 0x00F2:
                            ports.DSPAddress = value;
                            break;

                        case 0x00F3:
                            if ((ports.DSPAddress & 0x80) == 0)
                            {
                                // ENDX is read-only status; writing it clears the flags.
                                if (ports.DSPAddress == 0x7C)
                                    ports.DSPRegisters[0x7C] = 0;
                                else if (ports.DSPAddress == 0x4C)
                                    dsp.QueueKeyOn(value);
                                else
                                    ports.DSPRegisters[ports.DSPAddress] = value;
                            }
                            break;

                        case >= 0x00F4 and <= 0x00F7:
                            ports.APUToCPU[memAddr & 3] = value;
                            break;

                        case >= 0x00FA and <= 0x00FC:
                            AudioTimerTargets[memAddr - 0x00FA] = value;
                            break;

                        case 0x00F0 or 0x00FD or 0x00FE or 0x00FF:
                            break;

                        default:
                            RAM.ARAM[memAddr] = value;
                            break;
                    }

                    // The physical ARAM also receives writes to the SMP's I/O page.
                    if (Debugger.MemoryWatches.AramActive) Debugger.MemoryWatches.SmpByte(cpu, memAddr, true, regIndex, value);
                    RAM.ARAM[memAddr] = value;
                    cpu.runState->Count++;
                    return 0;
                }

                case 16:
                {
                    ushort secondAddress = (ushort)(memAddr + 1);
                    byte low = cpu.GPr[regIndex].u8;
                    byte high = cpu.GPr[regIndex].u8H;
                    cpu.GPr[AudioCPU.DATA].u8 = low;
                    int result = Write_SMP(cpu, memAddr, AudioCPU.DATA, 8);
                    if (result < 0)
                        return result;
                    cpu.GPr[AudioCPU.DATA].u8 = high;
                    return Write_SMP(cpu, secondAddress, AudioCPU.DATA, 8);
                }

                default:
                    return AudioCPU.HardwareUnavailable;
            }
        }

        // Reset emulated hardware after the host unloads the cartridge.
        // The initialized CPU, audio and GPU device objects remain allocated.
        public void Reset()
        {
            SynchronizeVideo = null;
            DMAAccessDepth = 0;
            new Span<byte>(RAM.WRAM, RAM.SIZE_WRAM).Clear();
            new Span<byte>(RAM.ARAM, RAM.SIZE_ARAM).Clear();
            new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).Clear();
            new Span<byte>(RAM.CGRAM, RAM.SIZE_CGRAM).Clear();
            new Span<byte>(RAM.OAM, RAM.SIZE_OAM).Clear();

            OpenBus = 0;
            wramPortAddress = 0;
            AutoJoypadEnabled = false;

            controllers.Reset();
            gsu.Reset();
            dmac.Reset();
            cpuio.Reset();
            ppu.Reset();
            ResetAudio();
            InitializeMap();
        }

        public void ResetAudio()
        {
            AudioIPL = true;
            AudioControl = 0x80;
            audioTimerClock = 0;
            dsp.Reset();
            Array.Clear(AudioTimerTargets);
            Array.Clear(AudioTimerOutputs);
            Array.Clear(audioTimerStages);
            Array.Clear(ports.CPUToAPU);
            Array.Clear(ports.APUToCPU);
            ports.DSPAddress = 0;
        }

        public void AdvanceAudioTimers(long cycles)
        {
            long nextClock = audioTimerClock + cycles;

            for (int timer = 0; timer < 3; timer++)
            {
                if ((AudioControl & (1 << timer)) == 0)
                    continue;

                int divider = timer == 2 ? 16 : 128;
                long ticks = nextClock / divider - audioTimerClock / divider;
                int target = AudioTimerTargets[timer] == 0 ? 256 : AudioTimerTargets[timer];
                long stage = audioTimerStages[timer] + ticks;

                AudioTimerOutputs[timer] = (byte)((AudioTimerOutputs[timer] + stage / target) & 15);
                audioTimerStages[timer] = (ushort)(stage % target);
            }

            audioTimerClock = nextClock;
            dsp.Advance(cycles);
        }

        public void Dispose()
        {
            gsu.Dispose();

            if (romPin.IsAllocated)
                romPin.Free();

            if (sramPin.IsAllocated)
                sramPin.Free();


            Array.Clear(table);
        }
    }
}
