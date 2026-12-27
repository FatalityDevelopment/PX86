using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.GBAEmulator.HWController;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.Memory
{
    public unsafe struct MapEntry
    {
        public byte* mem8;
        public int pBase;
        public byte ramType;
        // A page holding watched bytes is Watched (Debugger.MemoryWatches); its own type is here.
        public byte watchType;
    }

    public sealed unsafe partial class Bus : IDisposable
    {
        public const byte Unmapped = 0, Bios = 1, WorkRAM = 2, InternalRAM = 3;
        public const byte Hardware = 4, PaletteRAM = 5, VideoRAM = 6, ObjectRAM = 7;
        public const byte ROM = 8, SaveRAM = 9, Watched = 10;

        public readonly MapEntry[] table = new MapEntry[0x10000];
        private readonly List<GCHandle> pins = new();
        private readonly int[] romNonSequentialWait = new int[3];
        private readonly int[] romSequentialWait = new int[3];
        private int saveWait;
        private long clock;
        private long soundEventClock = -1;
        private bool advancing;
        private uint prefetchAddress;
        private int prefetchCount, prefetchPhase;
        private long prefetchClock;

        public readonly Cartridge cartridge;
        public readonly CPUIO cpuio = new();
        public readonly Controller controllers;
        public readonly Timers timers;
        public readonly DMAC dmac;
        public readonly APU apu;
        public readonly PPU ppu;
        public readonly byte[] Registers = new byte[0x400];

        public bool BIOSLoaded;
        public uint OpenBus, BIOSLatch;

        public Bus()
        {
            cartridge = new Cartridge(this);
            controllers = new Controller(this);
            apu = new APU(this);
            timers = new Timers(this);
            dmac = new DMAC(this);
            ppu = new PPU(this);
            InitializeMap();
            UpdateWaitStates();
        }

        private void Map(uint first, uint length, byte* pointer, int size, byte type)
        {
            for (uint offset = 0; offset < length; offset += 0x1000)
            {
                int physical = pointer == null ? 0 : (int)(offset % (uint)size);
                if (type == VideoRAM)
                {
                    physical = (int)(offset & 0x1ffff);
                    if (physical >= 0x18000)
                        physical -= 0x8000;
                }

                table[(first + offset) >> 12] = new MapEntry
                {
                    mem8 = pointer,
                    pBase = physical,
                    ramType = type
                };
            }
        }

        public void InitializeMap()
        {
            foreach (GCHandle pin in pins)
                pin.Free();
            pins.Clear();
            Array.Clear(table);

            GCHandle bios = GCHandle.Alloc(RAM.BIOS, GCHandleType.Pinned);
            pins.Add(bios);
            Map(0, 0x4000, (byte*)bios.AddrOfPinnedObject(), RAM.BIOS.Length, Bios);
            Map(0x02000000, 0x1000000, RAM.EWRAM, RAM.SIZE_EWRAM, WorkRAM);
            Map(0x03000000, 0x1000000, RAM.IWRAM, RAM.SIZE_IWRAM, InternalRAM);
            Map(0x04000000, 0x1000, null, 0, Hardware);
            Map(0x05000000, 0x1000000, RAM.Palette, RAM.SIZE_Palette, PaletteRAM);
            Map(0x06000000, 0x1000000, RAM.VRAM, RAM.SIZE_VRAM, VideoRAM);
            Map(0x07000000, 0x1000000, RAM.OAM, RAM.SIZE_OAM, ObjectRAM);

            for (uint first = 0x08000000; first < 0x0e000000; first += 0x2000000)
                Map(first, 0x2000000, null, 0, ROM);

            Map(0x0e000000, 0x2000000, null, 0, SaveRAM);
        }

        public int LoadBIOS(string path)
        {
            BIOSLoaded = false;
            if (!File.Exists(path))
                return -2;

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length != RAM.BIOS.Length)
                    return -2;

                bytes.CopyTo(RAM.BIOS, 0);
                BIOSLoaded = true;
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return -2;
            }
        }

        // count: the CPU's cycle count the devices start at. The firmware's own reset keeps it running.
        public void Reset(long count = 0)
        {
            new Span<byte>(RAM.EWRAM, RAM.SIZE_EWRAM).Clear();
            new Span<byte>(RAM.IWRAM, RAM.SIZE_IWRAM).Clear();
            new Span<byte>(RAM.Palette, RAM.SIZE_Palette).Clear();
            new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).Clear();
            new Span<byte>(RAM.OAM, RAM.SIZE_OAM).Clear();
            Array.Clear(Registers);

            clock = count;
            soundEventClock = -1;
            prefetchAddress = 0;
            prefetchCount = prefetchPhase = 0;
            prefetchClock = count;
            OpenBus = 0;
            BIOSLatch = 0;
            cpuio.Reset();
            ResetSerial();
            UpdateWaitStates();
            dmac.Reset();
            timers.Reset();
            apu.Reset();
            ppu.Reset();
            controllers.Inject(0, 0);
        }

        // Recalculate cartridge wait states only when WAITCNT changes.
        // Instruction fetches use the cached values below.
        public void UpdateWaitStates()
        {
            prefetchAddress = 0;
            prefetchCount = prefetchPhase = 0;
            soundEventClock = -1;
            int wait = cpuio.WAITCNT;
            saveWait = ((wait & 3) switch
            {
                0 => 4,
                1 => 3,
                2 => 2,
                _ => 8
            }) + 1;

            for (int area = 0; area < 3; area++)
            {
                int shift = 2 + area * 3;
                romNonSequentialWait[area] = ((wait >> shift) & 3) switch
                {
                    0 => 4,
                    1 => 3,
                    2 => 2,
                    _ => 8
                };
                romSequentialWait[area] = (wait & (1 << (shift + 2))) != 0 ? 1 : 2 << area;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int AccessCycles(uint address, int bits, bool sequential)
        {
            int region = (int)(address >> 24);
            if (region == 2)
                return bits == 32 ? 6 : 3;
            if (region is 5 or 6)
                return bits == 32 ? 2 : 1;
            if (region is 14 or 15)
                return saveWait;

            if (region >= 8 && region <= 13)
            {
                int area = (region - 8) >> 1;
                int sequentialWait = romSequentialWait[area];
                return 1 + (sequential && (address & 0x1ffff) != 0 ? sequentialWait : romNonSequentialWait[area])
                    + (bits == 32 ? 1 + sequentialWait : 0);
            }

            return 1;
        }

        public int Read_CPU(MainCPU cpu, uint address, int register, int bits, bool sequential = false, bool instruction = false)
        {
            uint aligned = bits == 32 ? address & ~3u : bits == 16 ? address & ~1u : address;
            bool gamePak = address >= 0x08000000 && address < 0x10000000;
            bool prefetch = instruction && address >= 0x08000000 && address < 0x0E000000 &&
                (cpuio.WAITCNT & 0x4000) != 0 && !cartridge.IsEEPROM(address);
            if (prefetch && sequential && aligned == prefetchAddress)
            {
                // The hardware queue holds eight halfwords. Internal cycles and
                // accesses off the Game Pak bus let its next transfer progress.
                for (int half = 0; half < (bits == 32 ? 2 : 1); half++)
                {
                    long idle = cpu.runState->Count - prefetchClock;
                    while (idle > 0 && prefetchCount < 8)
                    {
                        uint tail = prefetchAddress + (uint)prefetchCount * 2;
                        int cost = AccessCycles(tail, 16, true);
                        int elapsed = (int)Math.Min(idle, cost - prefetchPhase);
                        idle -= elapsed;
                        prefetchPhase += elapsed;
                        if (prefetchPhase == cost)
                        {
                            prefetchCount++;
                            prefetchPhase = 0;
                        }
                    }
                    prefetchClock = cpu.runState->Count;
                    if (prefetchCount != 0)
                    {
                        prefetchCount--;
                        cpu.runState->Count++;
                    }
                    else
                    {
                        cpu.runState->Count += AccessCycles(prefetchAddress, 16, true) - prefetchPhase;
                        prefetchPhase = 0;
                        prefetchClock = cpu.runState->Count;
                    }
                    prefetchAddress += 2;
                }
            }
            else
            {
                cpu.runState->Count += AccessCycles(address, bits, sequential);
                if (prefetch)
                {
                    prefetchAddress = aligned + (bits == 32 ? 4u : 2u);
                    prefetchCount = prefetchPhase = 0;
                    prefetchClock = cpu.runState->Count;
                }
                else if (gamePak || instruction || register == MainCPU.DMA)
                {
                    prefetchAddress = 0;
                    prefetchCount = prefetchPhase = 0;
                }
            }
            uint value = OpenBus;
            if (address >= 0x10000000)
            {
                cpu.GPr[register].u32 = BitOperations.RotateRight(value, (int)(address & 3) * 8);
                return 0;
            }

            ref MapEntry entry = ref table[(aligned >> 12) & 0xffff];
            byte type = entry.ramType;
            if (type == Watched) type = Debugger.MemoryWatches.Read(cpu, ref entry, address, aligned, bits, register, instruction);
            switch (type)
            {
                case Bios:
                    if (cpu.runState->Address < 0x4000)
                    {
                        BIOSLatch = *(uint*)(entry.mem8 + (aligned & ~3u));
                    }
                    value = BIOSLatch >> ((int)(aligned & 3) * 8);
                    break;

                case Hardware:
                    value = ReadHardware(aligned, bits);
                    break;

                case ROM:
                    if (bits == 16 && cartridge.IsEEPROM(address))
                    {
                        value = cartridge.ReadEEPROM(cpu.runState->Count);
                        break;
                    }

                    uint offset = aligned & 0x1ffffff;
                    byte[] rom = cartridge.ROM;
                    int width = bits >> 3;
                    if (offset + (uint)width <= (uint)cartridge.ROMSize)
                    {
                        ref byte first = ref rom[(int)offset];
                        value = width == 4 ? Unsafe.ReadUnaligned<uint>(ref first) :
                            width == 2 ? Unsafe.ReadUnaligned<ushort>(ref first) : first;
                    }
                    else
                    {
                        value = offset < (uint)cartridge.ROMSize ? rom[(int)offset] : (offset >> ((offset & 1) == 0 ? 1 : 9)) & 255;
                        for (int i = 1; i < width; i++)
                        {
                            uint location = offset + (uint)i;
                            uint data = location < (uint)cartridge.ROMSize
                                ? rom[(int)location]
                                : (byte)(location >> (((i & 1) == 0) ? 1 : 9));
                            value |= data << (i * 8);
                        }
                    }
                    break;

                case SaveRAM:
                    value = (uint)cartridge.ReadSave(address) * 0x01010101;
                    break;

                case Unmapped:
                    value >>= (int)(aligned & 3) * 8;
                    break;

                default:
                    int mask = type is PaletteRAM or ObjectRAM ? 0x3ff : 0xfff;
                    byte* pointer = entry.mem8 + entry.pBase + (aligned & (uint)mask);
                    value = bits == 32 ? *(uint*)pointer : bits == 16 ? *(ushort*)pointer : *pointer;
                    break;
            }

            if (bits == 8)
                value &= 0xff;
            if (bits == 16)
                value &= 0xffff;

            if (instruction)
                OpenBus = bits == 16 ? value | (value << 16) : value;
            else if (bits != 8)
                value = BitOperations.RotateRight(value, (int)(address & (bits == 32 ? 3u : 1u)) * 8);

            cpu.GPr[register].u32 = value;
            return 0;
        }

        public int Write_CPU(MainCPU cpu, uint address, int register, int bits, bool sequential = false)
        {
            if (address >= 0x08000000 && address < 0x10000000 || register == MainCPU.DMA)
            {
                prefetchAddress = 0;
                prefetchCount = prefetchPhase = 0;
            }
            cpu.runState->Count += AccessCycles(address, bits, sequential);
            if (address >= 0x10000000)
                return 0;

            uint value = cpu.GPr[register].u32;
            uint aligned = bits == 32 ? address & ~3u : bits == 16 ? address & ~1u : address;
            ref MapEntry entry = ref table[aligned >> 12];
            byte type = entry.ramType;
            if (type == Watched) type = Debugger.MemoryWatches.Write(cpu, ref entry, address, aligned, bits, register);

            if (type == ROM && bits == 16 && cartridge.IsEEPROM(address))
            {
                cartridge.WriteEEPROM(value, cpu.runState->Count);
                return 0;
            }

            if (type == Hardware)
            {
                WriteHardware(cpu, aligned, value, bits);
                return 0;
            }

            if (type == SaveRAM)
            {
                int shift = (int)(address & (uint)(bits / 8 - 1)) * 8;
                cartridge.WriteSave(address, (byte)(value >> shift));
                return 0;
            }

            if (type is Unmapped or Bios or ROM)
                return 0;
            if (bits == 8 && type == ObjectRAM)
                return 0;

            if (bits == 8 && type == VideoRAM &&
                entry.pBase + (aligned & 0xFFF) >= ((Registers[0] & 7) >= 3 ? 0x14000 : 0x10000))
                return 0;

            if (bits == 8 && type is PaletteRAM or VideoRAM)
            {
                aligned &= ~1u;
                value = (value & 255) * 0x101;
                bits = 16;
            }

            int mask = type is PaletteRAM or ObjectRAM ? 0x3ff : 0xfff;
            byte* pointer = entry.mem8 + entry.pBase + (aligned & (uint)mask);
            if (bits == 32)
                *(uint*)pointer = value;
            else if (bits == 16)
                *(ushort*)pointer = (ushort)value;
            else
                *pointer = (byte)value;

            return 0;
        }

        // The halted CPU only wakes on a device event: go straight to the next one.
        public void AdvanceIdle(MainCPU cpu, long limit)
        {
            int next = Math.Min(Math.Min(ppu.CyclesToEvent, timers.CyclesToOverflow()), Math.Min(apu.CyclesToSample, CyclesToSerialEvent()));
            long idle = clock + next - cpu.runState->Count;
            cpu.runState->Count += Math.Max(1, Math.Min(idle, limit));
            Advance(cpu);
        }

        public void Advance(MainCPU cpu)
        {
            if (advancing)
                return;

            advancing = true;
            while (clock < cpu.runState->Count)
            {
                // Sound timer configuration changes only on register writes or an
                // overflow. Reuse its absolute deadline between CPU instructions.
                if (soundEventClock < clock)
                {
                    int soundCycles = timers.CyclesToSoundEvent();
                    soundEventClock = soundCycles == int.MaxValue ? long.MaxValue : clock + soundCycles;
                }

                int elapsed = (int)Math.Min(cpu.runState->Count - clock, ppu.CyclesToEvent);
                if (soundEventClock - clock < elapsed)
                    elapsed = (int)(soundEventClock - clock);

                clock += elapsed;
                AdvanceSerial(elapsed);
                timers.Advance(elapsed);
                apu.Advance(elapsed);
                ppu.Advance(cpu, elapsed);
                if (clock >= soundEventClock)
                    soundEventClock = -1;
            }
            advancing = false;
            if (dmac.HasPending)
                dmac.Run(cpu);
        }

        public void Dispose()
        {
            foreach (GCHandle pin in pins)
                pin.Free();
            pins.Clear();
        }
    }
}
