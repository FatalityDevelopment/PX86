using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using Pad = PX86.GBAEmulator.HWController.Controller;

namespace PX86.GBAEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "gba";
    public override string Name => "Game Boy Advance";
    public override Processor[] Processors { get; } =
    [
        new("arm7", "ARM7TDMI", "arm-v4t", 32, [.. Bank("r", 13, 32), new("sp", 32, 13, Alias: "r13"),
            new("lr", 32, 14, Alias: "r14"), new("pc", 32, 32, Alias: "r15"),
            new("cpsr", 32, 0, 1, "status"), new("spsr", 32, 1, 1, "status")], InstructionBytes: 4)
    ];

    public override (string Console, (string Name, string Key, string? Enable)[] Files) Firmware =>
        ("GameBoy Advance", [("bios", "bios_file", "use_bios")]);
    public override bool InstallsBreakpoints => true;
    public override int BreakpointCpu
    {
        get
        {
            var cpu = Debugger.cpu;
            return backend.paused && cpu != null && cpu.runState != null && cpu.BreakpointResume != null &&
                cpu.BreakpointResume == cpu.BreakpointAt(cpu.runState->Address) ? 0 : -1;
        }
    }
    public override object BreakpointLock => Debugger.BreakPointLock;
    public override Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints => Debugger.BreakPoints;
    public override bool SetBreakpoint(int processor, ulong key) => Debugger.SetBreakPoint(processor, key, 1, 8);
    public override bool RemoveBreakpoint(int processor, ulong key) => Debugger.ClearBreakPoint(processor, key);
    public override bool ClearBreakpoints(int processor) => Debugger.ClearAllBreakPoints(processor);

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || Debugger.cpu == null) return false;
        Debugger.cpu.StackTrace(frames);
        return true;
    }

    public override bool Running => backend.running;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public override string Title => Debugger.cpu?.bus.cartridge.Title ?? "";
    public override string GamePath => backend.loadedGameFile ?? "";
    public override string StatePath(int slot)
    {
        string directory = SaveStates.SaveState.StateDirectory(GamePath);
        return directory.Length == 0 ? "" : System.IO.Path.Combine(directory, $"Slot{slot}.sav");
    }

    public override bool Step(int processor) => Debugger.CpuStep(processor);

    // The CPU's bus, and the memories it executes from.
    public override MemorySpace[] Spaces { get; } =
        [new("arm7", 0, 1UL << 32, true), new("bios", 0, 0x4000, false, 0, false), new("ewram", 0, Memory.RAM.SIZE_EWRAM, true, 0x02000000, false),
         new("iwram", 0, Memory.RAM.SIZE_IWRAM, true, 0x03000000, false), new("rom", 0, 0x2000000, false, 0x08000000, false),
         // Memories by their own offsets (VRAM: the 96 KiB as stored; save: SRAM, or flash with bank 1 at 0x10000).
         new("palette", 0, Memory.RAM.SIZE_Palette, true, 0x05000000, false), new("vram", 0, Memory.RAM.SIZE_VRAM, true, 0x06000000, false),
         new("oam", 0, Memory.RAM.SIZE_OAM, true, 0x07000000, false), new("save", 0, 0x20000, true, 0x0E000000, false)];

    // Memory watches: by CPU address (each page through the bus map, every mirror), or by offset in
    // a memory; watched for the CPU, the firmware's own copies and DMA.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = Debugger.cpu;
        if (cpu == null || length == 0) return false;
        List<MemoryWatches.Range> ranges = new();
        if (space == 0)
        {
            if (address + length > 1UL << 32 || !MemoryWatches.BusRanges(cpu.bus, (uint)address, length, ranges)) return false;
        }
        else
        {
            (long Offset, ulong Size) memory = space switch
            {
                1 => (MemoryWatches.BiosBase, 0x4000UL),
                2 => (Memory.MemoryLayout.EWRAM, (ulong)Memory.RAM.SIZE_EWRAM),
                3 => (Memory.MemoryLayout.IWRAM, (ulong)Memory.RAM.SIZE_IWRAM),
                4 => (MemoryWatches.RomBase, 0x2000000UL),
                5 => (Memory.MemoryLayout.Palette, (ulong)Memory.RAM.SIZE_Palette),
                6 => (Memory.MemoryLayout.VRAM, (ulong)Memory.RAM.SIZE_VRAM),
                7 => (Memory.MemoryLayout.OAM, (ulong)Memory.RAM.SIZE_OAM),
                8 => (MemoryWatches.SaveBase, 0x20000UL),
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

    public override bool SupportsTrace(int processor) => processor == 0;
    public override void TraceExecution(int processor, bool on) => Trace.Execution(processor, on);

    // By the bus map. A write to the ROM or the BIOS reaches no memory, nor does the EEPROM's window.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (processor != 0 || address >= 0x10000000 || Debugger.cpu is not { } cpu) return false;
        var bus = cpu.bus;
        ref Memory.MapEntry entry = ref bus.table[address >> 12];
        byte type = entry.ramType == Memory.Bus.Watched ? entry.watchType : entry.ramType;
        uint size = Memory.RAM.SIZE_Palette - 1;
        switch (type)
        {
            case Memory.Bus.Bios when !write: (space, offset) = (1, address & 0x3FFF); break;
            case Memory.Bus.WorkRAM: (space, offset) = (2, (uint)entry.pBase + (address & 0xFFF)); break;
            case Memory.Bus.InternalRAM: (space, offset) = (3, (uint)entry.pBase + (address & 0xFFF)); break;
            case Memory.Bus.ROM when !write && !bus.cartridge.IsEEPROM(address) && (address & 0x1FFFFFF) < (uint)bus.cartridge.ROMSize:
                (space, offset) = (4, address & 0x1FFFFFF); break;
            case Memory.Bus.PaletteRAM: (space, offset) = (5, address & 0x3FF); break;
            case Memory.Bus.VideoRAM: (space, offset) = (6, (uint)entry.pBase + (address & 0xFFF)); break;
            case Memory.Bus.ObjectRAM: (space, offset) = (7, address & 0x3FF); break;
            case Memory.Bus.SaveRAM: (space, offset) = (8, (uint)bus.cartridge.SaveOffset(address)); break;
        }
        return space >= 0;
    }

    // The caption's once-a-second rates.
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        var cpu = Debugger.cpu;
        if (cpu == null) return false;
        ReadOnlySpan<byte> memory = space switch
        {
            1 => Memory.RAM.BIOS,
            2 => new ReadOnlySpan<byte>(Memory.RAM.EWRAM, Memory.RAM.SIZE_EWRAM),
            3 => new ReadOnlySpan<byte>(Memory.RAM.IWRAM, Memory.RAM.SIZE_IWRAM),
            4 => cpu.bus.cartridge.ROM.AsSpan(0, cpu.bus.cartridge.ROMSize),
            5 => new ReadOnlySpan<byte>(Memory.RAM.Palette, Memory.RAM.SIZE_Palette),
            6 => new ReadOnlySpan<byte>(Memory.RAM.VRAM, Memory.RAM.SIZE_VRAM),
            7 => new ReadOnlySpan<byte>(Memory.RAM.OAM, Memory.RAM.SIZE_OAM),
            8 => cpu.bus.cartridge.Save,
            _ => default
        };
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override ulong PhysicalKey(int processor, uint address)
    {
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null) return 0;
        BreakpointEntry* entry = cpu.BreakpointAt(address);
        if (entry == null) return 0;
        long index = entry - cpu.Breakpoints;
        return index >= Memory.MemoryLayout.BREAKPOINT_ROM ? (5UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_ROM) * 2
            : index >= Memory.MemoryLayout.BREAKPOINT_IWRAM ? (4UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_IWRAM) * 2
            : index >= Memory.MemoryLayout.BREAKPOINT_EWRAM ? (3UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_EWRAM) * 2
            : (2UL << 32) | (ulong)index * 2;
    }
    public override byte[] Read(uint address, byte length) => Debugger.Read(address, length);
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 2 => 1, 3 => 2, 5 => 3, 6 => 4, 7 => 5, 8 => 7, _ => -1 }, offset);
    public override bool Write(uint address, byte[] data) => Debugger.Write(address, data, (byte)data.Length);

    public override string Isa(int processor) => Debugger.cpu != null && Debugger.cpu.CPSR != null &&
        (*Debugger.cpu.CPSR & CPU.CPU.T) != 0 ? "thumb" : "arm-v4t";

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null || cpu.runState == null || cpu.GPr == null || cpu.CPSR == null)
            return false;
        if (category == 0 && (index == 15 || index == 32))
        {
            if (writing)
            {
                uint alignment = (*cpu.CPSR & CPU.CPU.T) != 0 ? 1u : 3u;
                if ((value & alignment) != 0) return false;
                cpu.Position = (uint)value;
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
            }
            else value = cpu.Position;
        }
        else if (category == 0 && index < 15)
        {
            if (writing) cpu.GPr[index].u32 = (uint)value;
            else value = cpu.GPr[index].u32;
        }
        else if (category == 1 && index == 0)
        {
            if (writing)
            {
                if ((value & 31) is not (0x10 or 0x11 or 0x12 or 0x13 or 0x17 or 0x1B or 0x1F))
                    return false;
                cpu.SetStatus((uint)value);
                cpu.runState->GlobalIndex = uint.MaxValue;
                cpu.runState->Sequential = false;
            }
            else value = *cpu.CPSR;
        }
        else if (category == 1 && index == 1 && cpu.SPSR != null)
        {
            if (writing) *cpu.SPSR = (uint)value;
            else value = *cpu.SPSR;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("b"), new("a"), new("select"), new("start"), new("l"), new("r")];

    // The controls' pad bits, in Controls order.
    private static readonly int[] ControlBits =
        [Pad.Up, Pad.Right, Pad.Down, Pad.Left, Pad.B, Pad.A, Pad.Select, Pad.Start, Pad.L, Pad.R];

    // What the port reads now, the debugger's part included.
    public override bool ReadInput(int port, Span<byte> values)
    {
        if ((uint)port >= (uint)Ports || Debugger.cpu == null) return false;
        int held = Debugger.cpu.bus.controllers.Live;
        for (int i = 0; i < ControlBits.Length; i++) values[i] = (held & ControlBits[i]) != 0 ? (byte)255 : (byte)0;
        return true;
    }

    // All the debugger holds on the port now: a control it leaves out is the host's own.
    public override bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release)
    {
        if ((uint)port >= (uint)Ports || Debugger.cpu == null) return false;
        int held = 0, pressed = 0;
        if (!release)
            for (int i = 0; i < ControlBits.Length && i < values.Length; i++)
                if ((mask & (1u << i)) != 0)
                {
                    held |= ControlBits[i];
                    if (values[i] != 0) pressed |= ControlBits[i];
                }
        Debugger.cpu.bus.controllers.Inject(held, pressed);
        return true;
    }
}
