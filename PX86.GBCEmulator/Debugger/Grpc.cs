using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using PX86.Grpc;
using Pad = PX86.GBCEmulator.HWController.Controller;

namespace PX86.GBCEmulator.Debugger;

public sealed unsafe partial class Grpc(Program backend) : GrpcAdapter
{
    public override string SystemId => "gbc";
    public override string Name => "Game Boy Color";
    public override Processor[] Processors { get; } =
    [
        new("sm83", "SM83", "sm83", 16, [new("b", 8, 0), new("c", 8, 1), new("d", 8, 2),
            new("e", 8, 3), new("h", 8, 4), new("l", 8, 5), new("a", 8, 7), new("f", 8, 8),
            new("sp", 16, 9), new("pc", 16, 32)], InstructionBytes: 1)
    ];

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

    // The CPU's bus (read through it only by its own debugger), and the memories it executes from.
    public override MemorySpace[] Spaces { get; } =
        [new("sm83", 0, 0x10000, true), new("rom", 0, 0x800000, false, 0, false), new("sram", 0, 0x20000, true, 0, false),
         new("wram", 0, Memory.RAM.SIZE_WRAM, true, 0, false), new("hram", 0, Memory.RAM.SIZE_HRAM, true, 0, false)];

    // Memory watches: by CPU address (each byte through the banking as it stands; registers and
    // unmapped bytes are skipped), or by offset in ROM, save RAM, work RAM or HRAM; watched on
    // every alias of those bytes, for the CPU and the DMA units.
    public override bool SupportsWatches => true;
    public override bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write)
    {
        var cpu = Debugger.cpu;
        if (cpu == null || length == 0 || space < 0 || space >= Spaces.Length || address + length > Spaces[space].Size) return false;
        List<MemoryWatches.Range> ranges = new();
        void Add(int backing, uint offset, ulong at)
        {
            if (ranges.Count != 0 && ranges[^1].Backing == backing && ranges[^1].Offset + ranges[^1].Length == offset)
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + 1 };
            else ranges.Add(new(backing, offset, 1, at));
        }
        if (space == 0)
        {
            for (ulong at = address; at < address + length; at++)
            {
                int backing = MemoryWatches.Locate(cpu.bus, (ushort)at, false, true, out int offset);
                if (backing < 0 && at is >= 0x8000 and < 0xA000 or >= 0xFE00 and < 0xFEA0)
                    backing = MemoryWatches.Locate(cpu.bus, (ushort)at, true, true, out offset);
                if (backing >= 0) Add(backing, (uint)offset, at);
            }
        }
        else
        {
            int backing = space switch { 1 => MemoryWatches.Rom, 2 => MemoryWatches.Save, 3 => MemoryWatches.Wram, _ => MemoryWatches.Hram };
            ranges.Add(new(backing, (uint)address, (uint)length, address));
        }
        return MemoryWatches.Add(new(id, space, address, length, read, write, ranges.ToArray()));
    }
    public override bool RemoveWatch(ulong id) => MemoryWatches.Remove(id);
    public override (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() =>
        Array.ConvertAll(MemoryWatches.Snapshot(), w => (w.Id, w.Space, w.Address, w.Length, w.Read, w.Write));
    public override bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        bool hit = MemoryWatches.Hit(out var watch, out address, out length, out write, out cpu);
        id = watch.Id;
        return hit;
    }
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value)
    {
        value[0] = MemoryWatches.Value;
        return value.Length == 1;
    }

    public override bool SupportsTrace(int processor) => processor == 0;
    public override void TraceExecution(int processor, bool on) => Trace.Execution(processor, on);

    // As the banks stand now; a write to the ROM is the mapper's, not the memory's, and the video
    // memories have no space.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        if (processor != 0 || address > 0xFFFF || Debugger.cpu is not { } cpu) return false;
        int backing = MemoryWatches.Locate(cpu.bus, (ushort)address, write, true, out int at);
        space = backing switch
        {
            MemoryWatches.Rom => 1, MemoryWatches.Save => 2, MemoryWatches.Wram => 3, MemoryWatches.Hram => 4, _ => -1
        };
        offset = (uint)at;
        return space >= 0;
    }

    public override bool ReadPhysical(int space, ulong offset, Span<byte> destination)
    {
        var cpu = Debugger.cpu;
        if (cpu == null) return false;
        var cartridge = cpu.bus.cartridge;
        ReadOnlySpan<byte> memory = space switch
        {
            1 => cartridge.ROM.AsSpan(0, cartridge.ROMSize),
            2 => cartridge.Save.AsSpan(0, cartridge.SaveSize),
            3 => new ReadOnlySpan<byte>(cpu.bus.ram.WRAM, Memory.RAM.SIZE_WRAM),
            4 => new ReadOnlySpan<byte>(cpu.bus.ram.HRAM, Memory.RAM.SIZE_HRAM),
            _ => default
        };
        if (offset > (ulong)memory.Length || (ulong)destination.Length > (ulong)memory.Length - offset) return false;
        memory.Slice((int)offset, destination.Length).CopyTo(destination);
        return true;
    }
    public override (int Region, uint Offset) WriteRegion(int space, uint offset) => (space switch { 2 => 7, 3 => 0, 4 => 3, _ => -1 }, offset);
    // The LCD memories too, though no code runs there.
    public override bool Write(uint address, byte[] data)
    {
        if (Debugger.cpu is not { } cpu) return false;
        uint end = address + (uint)data.Length;
        if (address >= 0x8000 && end <= 0xA000)
            return backend.DebuggerWindow!.WriteMemory(1, (address & 0x1FFF) | (cpu.bus.ColorMode ? (cpu.bus.Registers[0x4F] & 1u) << 13 : 0), data);
        return address >= 0xFE00 && end <= 0xFEA0 ? backend.DebuggerWindow!.WriteMemory(2, address - 0xFE00, data) : base.Write(address, data);
    }
    public override ulong PhysicalKey(int processor, uint address)
    {
        var cpu = Debugger.cpu;
        if (processor != 0 || cpu == null || address > 0xFFFF) return 0;
        BreakpointEntry* entry = cpu.BreakpointAt((ushort)address);
        if (entry == null) return 0;
        long index = entry - cpu.Breakpoints;
        return index >= Memory.MemoryLayout.BREAKPOINT_HRAM ? (5UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_HRAM)
            : index >= Memory.MemoryLayout.BREAKPOINT_WRAM ? (4UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_WRAM)
            : index >= Memory.MemoryLayout.BREAKPOINT_SAVE ? (3UL << 32) | (ulong)(index - Memory.MemoryLayout.BREAKPOINT_SAVE)
            : (2UL << 32) | (ulong)index;
    }

    public override bool SupportsStack => true;
    public override bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (processor != 0 || Debugger.cpu == null) return false;
        Debugger.cpu.StackTrace(frames);
        return true;
    }

    public override bool Running => backend.running;
    public override float? Fps => (float)backend.RateFps;
    public override float? Vbs => (float)backend.RateVbs;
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

    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        int category = reg.Bank, index = reg.Index;
        ulong value = writing ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : 0;
        bool valid = true;
        var cpu = Debugger.cpu;
        if (processor != 0 || category != 0 || cpu == null || cpu.runState == null || cpu.GPr == null)
            return false;
        if (index <= 5 || index == 7 || index == 8)
        {
            if (writing) cpu.GPr[index] = index == 8 ? (byte)(value & 0xF0) : (byte)value;
            else value = cpu.GPr[index];
        }
        else if (index == 9)
        {
            if (writing) cpu.SP = (ushort)value;
            else value = cpu.SP;
        }
        else if (index == 32)
        {
            if (writing)
            {
                cpu.Position = (ushort)value;
                cpu.runState->GlobalIndex = cpu.Position;
                cpu.HaltBug = false;
            }
            else value = cpu.Position;
        }
        else valid = false;

        if (!valid)
            return false;
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        return true;
    }

    public override int Ports => 1;
    public override Control[] Controls { get; } =
        [new("up"), new("right"), new("down"), new("left"), new("b"), new("a"), new("select"), new("start")];

    // The controls' pad bits, in Controls order.
    private static readonly int[] ControlBits =
        [Pad.Up, Pad.Right, Pad.Down, Pad.Left, Pad.B, Pad.A, Pad.Select, Pad.Start];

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
