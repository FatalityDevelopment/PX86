using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.SNESEmulator.Memory;
using Pad = PX86.SNESEmulator.HWController.Controller;

namespace PX86.SNESEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "snes";
    public override string Name => "SNES";
    public override Processor[] Processors { get; } =
    [
        new("scpu", "S-CPU", "65816", 24, [new("a", 16, 0), new("x", 16, 1), new("y", 16, 2),
            new("s", 16, 3), new("d", 16, 4), new("pc16", 16, 5), new("pc", 24, 32),
            new("p", 8, 0, 1), new("pbr", 8, 1, 1), new("dbr", 8, 2, 1), new("e", 1, 3, 1, Writable: false)], InstructionBytes: 1),
        new("smp", "SMP", "spc700", 16, [new("a", 8, 0), new("x", 8, 1), new("y", 8, 2),
            new("sp", 8, 3), new("p", 8, 0, 1), new("pc", 16, 32)], 1, InstructionBytes: 1),
        new("gsu", "GSU", "gsu", 24, [.. Bank("r", 16, 16, writableCount: 14),
            new("pc", 24, 32, Writable: false)], 2, InstructionBytes: 1)
    ];

    public override bool InstallsBreakpoints => true;
    public override bool CanBreak(int processor) => processor < 3;
    public override int BreakpointCpu
    {
        get
        {
            if (!backend.paused) return -1;
            var scpu = Debugger.scpu;
            if (scpu != null && scpu.BreakpointResume != null && scpu.BreakpointResume == scpu.BreakpointAt(scpu.Position)) return 0;
            var smp = Debugger.smp;
            if (smp != null && smp.BreakpointResume != null && smp.BreakpointResume == smp.BreakpointAt(smp.GPr[SMP.SMP.PC].u16)) return 1;
            var gsu = Debugger.gsu;
            if (gsu != null && gsu.GPr != null && gsu.BreakpointResume != null &&
                gsu.BreakpointResume == gsu.BreakpointAt(gsu.Position)) return 2;
            return -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override bool SupportsStack => true;
    // The GSU keeps no stack: where it is, and its link register.
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor == 0 && Debugger.scpu != null) Debugger.scpu.StackTrace(frames);
        else if (processor == 1 && Debugger.smp != null) Debugger.smp.StackTrace(frames);
        else if (processor == 2 && Debugger.gsu != null && Debugger.gsu.GPr != null)
        {
            frames.Add((0, Debugger.gsu.Position, 0, 0));
            frames.Add((0, (uint)Debugger.gsu.programBank << 16 | Debugger.gsu.GPr[11].u16, 0, 0));
        }
        else return false;
        return true;
    }
    public override string Title => Debugger.scpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    // The S-CPU's bus, then the memories each CPU executes from.
    public override MemorySpace[] Spaces { get; } =
        [new("scpu", 0, 1 << 24, true), new("rom", 0, 0x600000, false, 0, false), new("wram", 0, RAM.SIZE_WRAM, true, 0x7E0000, false),
         new("sram", 0, 0x80000, true, 0, false), new("aram", 1, RAM.SIZE_ARAM, true, 0, false), new("ipl", 1, 0x40, false, 0, false),
         new("gsu-rom", 2, 0x600000, false, 0, false), new("gsu-sram", 2, 0x80000, true, 0, false),
         // PPU memories by their own offsets.
         new("vram", 0, RAM.SIZE_VRAM, true, 0, false), new("cgram", 0, RAM.SIZE_CGRAM, true, 0, false), new("oam", 0, RAM.SIZE_OAM, true, 0, false)];

    // Memory watches: by S-CPU address (each byte through the bus map, every mirror), or by offset
    // in a memory; watched for the S-CPU, the SMP (ARAM), DMA/HDMA, the PPU ports, the DSP and the Super FX.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = Debugger.scpu;
        if (cpu == null || length == 0) return false;
        List<MemoryWatches.Range> ranges = new();
        if (space == 0)
        {
            if (address + length > 1UL << 24 || !MemoryWatches.BusRanges(cpu.bus, (uint)address, length, ranges)) return false;
        }
        else
        {
            (long Offset, ulong Size) memory = space switch
            {
                1 or 6 => (MemoryWatches.RomBase, 0x600000UL),
                2 => (Memory.MemoryLayout.WRAM, (ulong)RAM.SIZE_WRAM),
                3 or 7 => (MemoryWatches.SramBase, 0x80000UL),
                4 => (Memory.MemoryLayout.ARAM, (ulong)RAM.SIZE_ARAM),
                8 => (Memory.MemoryLayout.VRAM, (ulong)RAM.SIZE_VRAM),
                9 => (Memory.MemoryLayout.CGRAM, (ulong)RAM.SIZE_CGRAM),
                10 => (Memory.MemoryLayout.OAM, (ulong)RAM.SIZE_OAM),
                _ => (0, 0UL)
            };
            if (memory.Size == 0 || address + length > memory.Size) return false;
            MemoryWatches.AddRange(ranges, memory.Offset + (long)address, (uint)length, address);
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        MemoryWatches.Snapshot().Select(w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write)).ToArray();
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) => MemoryWatches.Value(value);

    public override bool SupportsTrace(int processor) => (uint)processor < 3;
    public override void TraceExecution(int processor, bool on) => Trace.Execution(processor, on);

    // By the S-CPU's bus map, and as the SMP and the GSU decode theirs; registers are no memory.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (address > 0xFFFFFF || Debugger.scpu is not { } cpu) return false;
        var bus = cpu.bus;
        int rom = bus.cartridge.ROMSize, sram = bus.cartridge.SRAMSize;
        if (processor == 0)
        {
            ref MapEntry entry = ref bus.table[address >> 12];
            if (entry.mem8 == null || entry.size == 0) return false;
            long at = MemoryWatches.SpanOf(entry, (int)(address & 0xFFF));
            (space, long first) = entry.ramType switch
            {
                Bus.RAM_TYPE_WRAM => (2, 0L), Bus.RAM_TYPE_SRAM => (3, MemoryWatches.SramBase),
                Bus.RAM_TYPE_ROM when !write => (1, MemoryWatches.RomBase), _ => (-1, 0L)
            };
            offset = (ulong)(at - first);
        }
        else if (processor == 1 && address <= 0xFFFF && address is < 0xF0 or > 0xFF)
            (space, offset) = bus.AudioIPL && address >= 0xFFC0 && !write ? (5, address & 63) : (4, address);
        else if (processor == 2 && bus.cartridge.SuperFX)
        {
            uint bank = (address >> 16) & 0x7F;
            if (bank >= 0x60 && sram != 0) (space, offset) = (7, (address & 0x1FFFFF) % (uint)sram);
            else if (bank < 0x60 && rom != 0 && !write)
                (space, offset) = (6, (uint)Bus.MirrorROM((int)(bank < 0x40 ? bank << 15 | address & 0x7FFF : address & 0x1FFFFF), rom));
        }
        return space >= 0;
    }

    // The caption's once-a-second rates.
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        var cartridge = Debugger.scpu?.bus.cartridge;
        if (cartridge == null) return false;
        ReadOnlySpan<byte> memory = space switch
        {
            1 => cartridge.ROM.AsSpan(0, cartridge.ROMSize),
            2 => new ReadOnlySpan<byte>(RAM.WRAM, RAM.SIZE_WRAM),
            3 => cartridge.SRAM.AsSpan(0, cartridge.SRAMSize),
            4 => new ReadOnlySpan<byte>(RAM.ARAM, RAM.SIZE_ARAM),
            5 => SMP.SMP.IPLView,
            6 => cartridge.ROM.AsSpan(0, cartridge.ROMSize),
            7 => cartridge.SRAM.AsSpan(0, cartridge.SRAMSize),
            8 => new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM),
            9 => new ReadOnlySpan<byte>(RAM.CGRAM, RAM.SIZE_CGRAM),
            10 => new ReadOnlySpan<byte>(RAM.OAM, RAM.SIZE_OAM),
            _ => default
        };
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override ulong PhysicalKey(int processor, uint address)
    {
        BreakpointEntry* entry = null, cache = null;
        if (processor == 0 && Debugger.scpu is { } scpu) { entry = scpu.BreakpointAt(address); cache = scpu.Breakpoints; }
        else if (processor == 1 && Debugger.smp is { } smp) { entry = smp.BreakpointAt(address); cache = smp.Breakpoints; }
        else if (processor == 2 && Debugger.gsu is { } gsu) { entry = gsu.BreakpointAt(address); cache = gsu.Breakpoints; }
        if (entry == null) return 0;
        long index = entry - cache;
        return index >= Memory.MemoryLayout.BREAKPOINT_GSU_SRAM ? (8UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_GSU_SRAM)
            : index >= Memory.MemoryLayout.BREAKPOINT_GSU_ROM ? (7UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_GSU_ROM)
            : index >= Memory.MemoryLayout.BREAKPOINT_IPL ? (6UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_IPL)
            : index >= Memory.MemoryLayout.BREAKPOINT_ARAM ? (5UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_ARAM)
            : index >= Memory.MemoryLayout.BREAKPOINT_SRAM ? (4UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_SRAM)
            : index >= Memory.MemoryLayout.BREAKPOINT_WRAM ? (3UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_WRAM)
            : (2UL << 32) | (ulong)index;
    }
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 2 => 0, 3 or 7 => 8, 4 => 1, 8 => 2, 9 => 3, 10 => 4, _ => -1 }, offset);
    public override bool Write(uint address, byte[] data) => Debugger.Write(address, data, (byte)data.Length);

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        if (processor == 0 && Debugger.scpu != null && Debugger.scpu.runState != null)
        {
            var cpu = Debugger.scpu;
            if (category == 0 && index <= 5)
            {
                if (writing)
                {
                    cpu.GPr[index].u16 = (ushort)value;
                    if (index == SCPU.SCPU.S && cpu.runState->Emulation)
                        cpu.GPr[index].u16 = (ushort)(0x100 | (byte)value);
                    if ((index == SCPU.SCPU.X || index == SCPU.SCPU.Y) && (*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                        cpu.GPr[index].u8H = 0;
                    cpu.runState->GlobalIndex = uint.MaxValue;
                }
                else value = cpu.GPr[index].u16;
            }
            else if (category == 0 && index == 32)
            {
                if (writing) { cpu.Position = (uint)value; cpu.runState->GlobalIndex = uint.MaxValue; }
                else value = cpu.Position;
            }
            else if (category == 1 && index <= 3)
            {
                if (writing)
                {
                    switch (index)
                    {
                        case 0:
                            *cpu.P = (byte)value;
                            if (cpu.runState->Emulation) *cpu.P |= SCPU.SCPU.FLAG_M | SCPU.SCPU.FLAG_X;
                            if ((*cpu.P & SCPU.SCPU.FLAG_X) != 0)
                            {
                                cpu.GPr[SCPU.SCPU.X].u8H = 0;
                                cpu.GPr[SCPU.SCPU.Y].u8H = 0;
                            }
                            break;
                        case 1: *cpu.PBR = (byte)value; break;
                        case 2: *cpu.DBR = (byte)value; break;
                        default: valid = false; break;
                    }
                    cpu.runState->GlobalIndex = uint.MaxValue;
                }
                else value = index switch { 0 => *cpu.P, 1 => *cpu.PBR, 2 => *cpu.DBR, _ => cpu.runState->Emulation ? 1u : 0u };
            }
            else valid = false;
        }
        else if (processor == 1 && Debugger.smp != null && Debugger.smp.runState != null)
        {
            var cpu = Debugger.smp;
            if (category == 0 && (index <= 4 || index == 32))
            {
                int register = index == 32 ? SMP.SMP.PC : index;
                if (writing)
                {
                    if (register == SMP.SMP.PC) cpu.GPr[register].u16 = (ushort)value;
                    else cpu.GPr[register].u8 = (byte)value;
                    cpu.runState->GlobalIndex = cpu.GPr[SMP.SMP.PC].u16;
                }
                else value = register == SMP.SMP.PC ? cpu.GPr[register].u16 : cpu.GPr[register].u8;
            }
            else if (category == 1 && index == 0)
            {
                if (writing) *cpu.P = (byte)value;
                else value = *cpu.P;
            }
            else valid = false;
        }
        else if (processor == 2 && Debugger.gsu != null && Debugger.gsu.GPr != null)
        {
            var cpu = Debugger.gsu;
            if (category == 0 && index < 16)
            {
                if (writing && index < 14) cpu.GPr[index].u16 = (ushort)value;
                else if (writing) valid = false; // R14/R15 alter the fetch pipelines.
                else value = cpu.GPr[index].u16;
            }
            else if (category == 0 && index == 32 && !writing)
                value = cpu.Position;
            else valid = false;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 2;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("x"), new("a"), new("b"), new("y"), new("select"), new("start"), new("l"), new("r")];

    // The controls' pad bits, in Controls order.
    private static readonly int[] ControlBits =
        [Pad.Up, Pad.Right, Pad.Down, Pad.Left, Pad.X, Pad.A, Pad.B, Pad.Y, Pad.Select, Pad.Start, Pad.L, Pad.R];

    // What the port reads now, the debugger's part included.
    public override bool ReadInput(int port, Span<byte> values)
    {
        if ((uint)port >= (uint)Ports || Debugger.scpu == null) return false;
        int held = Debugger.scpu.bus.controllers.Live(port);
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (held & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        return true;
    }

    // All the debugger holds on the port now: a control it leaves out is the host's own.
    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= (uint)Ports || Debugger.scpu == null) return false;
        int held = 0, pressed = 0;
        if (!release)
            for (int i = 0; i < ControlBits.Length && i < values.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    held |= ControlBits[i];
                    if (values[i] != 0) pressed |= ControlBits[i];
                }
        Debugger.scpu.bus.controllers.Inject(port, held, pressed);
        return true;
    }
}
